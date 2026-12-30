using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using Marten.Events.Archiving;
using Marten.Events.Daemon.Internals;
using Marten.Internal.Operations;
using Marten.Internal.Storage;
using Marten.Linq.SqlGeneration;
using Marten.Storage;
using Weasel.Postgresql.SqlGeneration;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Internal.Sessions;

[UnconditionalSuppressMessage("Trimming", "IL2087",
    Justification = "Class-level: generic method/type argument flows reflective Type values into a DAM-annotated target. Source preserved at the registration boundary.")]
public abstract partial class DocumentSessionBase
{
    public async Task<IProjectionStorage<TDoc, TId>> FetchProjectionStorageAsync<TDoc, TId>(string tenantId,
        CancellationToken cancellationToken) where TDoc : notnull where TId : notnull
    {
        // Check for custom projection storage providers (e.g., EF Core)
        if (Options.CustomProjectionStorageProviders.TryGetValue(typeof(TDoc), out var factory))
        {
            // Ensure ExtendedSchemaObjects (e.g. EF Core entity tables) are created
            await Database.EnsureStorageExistsAsync(typeof(StorageFeatures), cancellationToken).ConfigureAwait(false);
            return (IProjectionStorage<TDoc, TId>)factory(this, tenantId);
        }

        await Database.EnsureStorageExistsAsync(typeof(TDoc), cancellationToken).ConfigureAwait(false);
        if (tenantId == TenantId || tenantId.IsEmpty()) return new ProjectionStorage<TDoc, TId>(this, StorageForProjection<TDoc, TId>());

        var nested = ForTenant(tenantId);

        return new ProjectionStorage<TDoc, TId>((DocumentSessionBase)nested, StorageForProjection<TDoc, TId>());
    }
}

[UnconditionalSuppressMessage("Trimming", "IL2087",
    Justification = "Class-level: generic method/type argument flows reflective Type values into a DAM-annotated target. Source preserved at the registration boundary.")]
internal class ProjectionStorage<TDoc, TId>: IProjectionStorage<TDoc, TId> where TId : notnull where TDoc : notnull
{
    private readonly DocumentSessionBase _session;
    private readonly IDocumentStorage<TDoc, TId> _storage;

    public ProjectionStorage(DocumentSessionBase session, IDocumentStorage<TDoc, TId> storage)
    {
        _session = session;
        _storage = storage;
    }

    public Type IdType => typeof(TId);

    public TId Identity(TDoc document)
    {
        return _storage.Identity(document);
    }

    public string TenantId => _session.TenantId;
    public void HardDelete(TDoc snapshot)
    {
        var deletion = _storage.HardDeleteForDocument(snapshot, TenantId);
        _session.QueueOperation(deletion);
    }

    public void UnDelete(TDoc snapshot)
    {
        var deletion = new StatementOperation(_storage, new UnSoftDelete(_storage));
        var where = (ISqlFragment)_storage.ByIdFilter(_storage.Identity(snapshot));
        deletion.Wheres.Add(where);
        _session.QueueOperation(deletion);
    }

    public void Store(TDoc snapshot)
    {
        // #4667 — UpsertProjected (not Upsert) so we never read or mutate
        // _session.Versions / _session.Revisions from a daemon worker. The
        // projection runtime is by-contract not session-state-aware.
        var upsert = _storage.UpsertProjected(snapshot, TenantId);
        _session.QueueOperation(upsert);
        syncStreamVersionIntoData(snapshot, TenantId);
    }

    public void Delete(TId identity)
    {
        var deletion = _storage.DeleteForId(identity, TenantId);
        _session.QueueOperation(deletion);
    }

    /// <summary>
    ///     Remove the document with this identity outright, soft-deleted or not, as part of the batch (marten#6071,
    ///     jasperfx#1201). A per-identity rebuild clears the identity this way before it writes the re-fold, so a
    ///     stream that folds to nothing leaves no document and a soft-deleted row does not survive a fold that
    ///     recreates it.
    /// </summary>
    public void HardDeleteById(TId identity)
    {
        var deletion = _storage.HardDeleteForId(identity, TenantId);
        _session.QueueOperation(deletion);
    }

    public void HardDelete(TDoc snapshot, string tenantId)
    {
        var deletion = _storage.HardDeleteForDocument(snapshot, TenantId);
        _session.QueueOperation(deletion);
    }

    public void UnDelete(TDoc snapshot, string tenantId)
    {
        var deletion = new StatementOperation(_storage, new UnSoftDelete(_storage));
        var where1 = (ISqlFragment)_storage.ByIdFilter(_storage.Identity(snapshot));
        deletion.Wheres.Add(where1);

        if (_storage.TenancyStyle == TenancyStyle.Conjoined)
        {
            var tenantFilter = new WhereFragment("d.tenant_id = ?", TenantId);
            deletion.Wheres.Add(tenantFilter);
        }

        _session.QueueOperation(deletion);
    }

    public void Store(TDoc snapshot, TId id, string tenantId)
    {
        _storage.SetIdentity(snapshot, id);

        // #4667 — The ItemMap eject + IdentityMap-storage Store call below is
        // the GH-3850 fix: inline-projection-rewriting-an-immutable-aggregate
        // on an IdentitySession needs the freshly-built snapshot instance to
        // replace the stale identity-map entry so a subsequent FetchLatest on
        // the same session sees the new state. That ItemMap mutation is a race
        // source under the async daemon's parallel Block(10, ...) workers
        // (#4657), but the daemon never opts into UseIdentityMapForAggregates,
        // so we gate the identity-map maintenance on the same flag. The
        // default (false) case takes the session-state-free UpsertProjected
        // path; the opt-in (true) case preserves the GH-3850 semantics and
        // accepts the documented race risk per the #4667 Phase 3 design note
        // ("opt-in is not safe for parallel projection workers").
        if (((IMartenSession)_session).Options.EventGraph.UseIdentityMapForAggregates)
        {
            // The aggregate may already be in the identity map from a prior
            // SaveChangesAsync on the same session — for example, a
            // FetchForWriting → save → StartStream sequence. In that case
            // the projection has built a NEW snapshot instance for this save
            // and the duplicate-instance guard in IdentityMapDocumentStorage.store
            // would throw before the underlying event store can surface the
            // real conflict (ExistingStreamIdCollisionException). Evict the
            // stale entry so the new snapshot can take its place.
            _session.EjectAggregateFromIdentityMap<TDoc, TId>(id);

            // Put it in the identity map -- if necessary. #6473: the map of the session that holds this session's
            // aggregates, which for a ForTenant() session under single-tenanted events is its root's
            var owner = _session.AggregateIdentityMapSession;
            _storage.Store(owner, snapshot);

            // #6472: before the commit, so a commit that fails takes it out again
            var session = _session;
            var storage = _storage;
            session.OnAggregateProjectedIntoIdentityMap(() =>
            {
                storage.Eject(owner, snapshot);
                session.EjectAggregateFromIdentityMap<TDoc, TId>(id);
            });
        }
        else if (_session.TrackingMode != DocumentTracking.None)
        {
            // #6106: an identity-map or dirty-tracked session can still hold this aggregate from before the
            // commit, because FetchForWriting loads it through the session's own storage. Left there, every
            // later read in this session answers the snapshot this projection just replaced, so eject it and
            // let the next read go to the database. The daemon's sessions never track documents, so this
            // doesn't touch session state from its parallel workers (#4667).
            _storage.Eject(_session, snapshot);
        }

        var upsert = _storage.UpsertProjected(snapshot, tenantId);
        _session.QueueOperation(upsert);
        syncStreamVersionIntoData(snapshot, tenantId);
    }

    /// <summary>
    ///     #6452. Under quick append an inline single stream snapshot is projected before its stream's version is
    ///     known, so the upsert writes the stream's version into <c>mt_version</c> only and the JSON keeps whatever
    ///     the projection put on the version member (0 for a plain Append). Queue a statement right after the
    ///     upsert that copies <c>mt_version</c> into the JSON as well. Rich appends know the version up front.
    /// </summary>
    private void syncStreamVersionIntoData(TDoc snapshot, string tenantId)
    {
        var options = ((IMartenSession)_session).Options;
        if (options.EventGraph.AppendMode == EventAppendMode.Rich) return;

        // Only an inline projection runs in a session that is appending; the daemon's sessions append nothing and
        // project events read back from the database, whose versions are already known
        if (!_session.WorkTracker.Streams.Any()) return;

        var jsonKey = streamVersionJsonKey(options);
        if (jsonKey == null) return;

        var operation = new StatementOperation(_storage, new SyncStreamVersionIntoData(_storage, jsonKey));
        operation.Wheres.Add((ISqlFragment)_storage.ByIdFilter(_storage.Identity(snapshot)));
        if (_storage.TenancyStyle == TenancyStyle.Conjoined)
        {
            operation.Wheres.Add(new WhereFragment("d.tenant_id = ?", tenantId));
        }

        _session.QueueOperation(operation);
    }

    private bool _streamVersionJsonKeyResolved;
    private string? _streamVersionJsonKey;

    private string? streamVersionJsonKey(StoreOptions options)
    {
        if (_streamVersionJsonKeyResolved) return _streamVersionJsonKey;

        var mapping = options.Storage.MappingFor(typeof(TDoc));
        if (mapping.StreamVersionMember is { } member)
        {
            _streamVersionJsonKey = mapping.QueryMembers.FindMember(member).JsonPathSegment;
        }

        _streamVersionJsonKeyResolved = true;
        return _streamVersionJsonKey;
    }

    public void Delete(TId identity, string tenantId)
    {
        var deletion = _storage.DeleteForId(identity, tenantId);
        _session.QueueOperation(deletion);
    }

    public async Task<IReadOnlyDictionary<TId, TDoc>> LoadManyAsync(TId[] identities, CancellationToken cancellationToken)
    {
        // Nothing to look up -- e.g. an inline snapshot whose commit only STARTS streams, since the
        // projection asks only for the ids of streams being appended to. Neither load below short-circuits
        // an empty id array, so every such commit paid a round trip (and, with UseIdentityMapForAggregates
        // off, a connection of its own) for a query that could only return no rows.
        if (identities.Length == 0) return new Dictionary<TId, TDoc>();

        _session.ReadGuard?.Invoke(typeof(TDoc));

        // #4667 Phase 2 — default (UseIdentityMapForAggregates = false) routes
        // through LoadManyProjectedAsync, which opens a fresh connection and
        // uses a tracker-free deserialization path so the async daemon's
        // parallel slice workers never touch _session.Versions /
        // _session.ItemMap / _session.ChangeTrackers. The opt-in (true) case
        // preserves the inline-projection identity-map semantics by falling
        // through to the session-aware LoadManyAsync — at the cost of the
        // race the flag's design note already documents.
        //
        // #6411: a connection of its own cannot see what this session already wrote inside a transaction that
        // outlives SaveChangesAsync() (SessionOptions.ForTransaction, an ambient TransactionScope). The second
        // save in such a transaction then folded its events onto the snapshot from before the transaction, so
        // read through the session's own connection instead, with the query-only storage, which tracks nothing.
        var docs = ((IMartenSession)_session).Options.EventGraph.UseIdentityMapForAggregates
            ? await _storage.LoadManyAsync(identities, _session, cancellationToken).ConfigureAwait(false)
            : readsInsideTheSessionTransaction()
                ? await _session.QueryStorageFor<TDoc, TId>().LoadManyAsync(identities, _session, cancellationToken).ConfigureAwait(false)
                : await _storage.LoadManyProjectedAsync(identities, _session.Database, TenantId, cancellationToken).ConfigureAwait(false);
        return docs.ToDictionary(doc => _storage.Identity(doc));
    }

    public void SetIdentity(TDoc document, TId identity)
    {
        _storage.SetIdentity(document, identity);
    }

    public void StoreProjection(TDoc aggregate, IEvent lastEvent, AggregationScope scope)
    {
        // OverwriteProjected (not Overwrite) so we never touch _session.Versions. The async
        // daemon shares a single session across parallel slice handlers (Block(10, ...) inside
        // AggregationRunner.BuildBatchAsync), and IMartenSession is documented as not
        // thread-safe. The projection path doesn't need session-level tracking anyway --
        // the revision is set explicitly from the event below and IgnoreConcurrencyViolation
        // = true makes any tracker bookkeeping moot.
        var op = _storage.OverwriteProjected(aggregate, TenantId);
        if (op is IRevisionedOperation r)
        {
            // #5723: no cast. Revision, IEvent.Version and IEvent.Sequence are all long, and a multi-stream
            // revision is the global sequence, which passes int.MaxValue on a large store -- the case #4526 puts
            // on ILongVersioned and a bigint column. Narrowing an IRevisioned (int) member happens where the
            // value is written back to the document, not here.
            //
            // #6036: lastEvent is null when the slice held nothing after a Compacted<T>: the runner fast-forwards
            // over the snapshot and keeps only the events behind it. The snapshot's own mapped revision, when it
            // has one, is the version the compaction folded through. Otherwise the revision is left at 0, and the
            // single stream document is written at its stream's version, as Bug_6036 checks for both a new and an
            // existing document.
            if (lastEvent != null)
            {
                r.Revision = scope == AggregationScope.SingleStream ? lastEvent.Version : lastEvent.Sequence;
            }
            else if (_storage.MappedRevisionFor(aggregate) is { } mapped && mapped > 0)
            {
                r.Revision = mapped;
            }

            r.IgnoreConcurrencyViolation = true;
        }

        _session.QueueOperation(op);
    }

    public void ArchiveStream(TId sliceId, string tenantId)
    {
        // #4968: unwrap to the raw stream id and build the archive operation through the shared Weasel
        // seam (session.EventStorage().ArchiveStream) rather than instantiating ArchiveStreamOperation here.
        var streamId = streamIdUnwrapperFor<TId>()(sliceId);
        var op = _session.EventStorage().ArchiveStream(streamId, tenantId);

        _session.QueueOperation(op);
    }

    private static ImHashMap<Type, object> _archiveStreamIdUnwrappers = ImHashMap<Type, object>.Empty;

    // #4968: resolve the raw stream id (Guid/string) from TId, unwrapping a strong-typed id. The archive
    // operation itself is now built through the dialect's seam factory, so this only handles id extraction.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    private Func<TId, object> streamIdUnwrapperFor<TId>()
    {
        if (_archiveStreamIdUnwrappers.TryFind(typeof(TId), out var raw))
        {
            return (Func<TId, object>)raw;
        }

        Func<TId, object> unwrapper;
        if (((IMartenSession)_session).Options.Events.StreamIdentity == StreamIdentity.AsGuid)
        {
            if (typeof(TId) == typeof(Guid))
            {
                unwrapper = id => id;
            }
            else
            {
                var valueType = ValueTypeInfo.ForType(typeof(TId));
                var unWrapper = valueType.UnWrapper<TId, Guid>();
                unwrapper = id => unWrapper(id);
            }
        }
        else
        {
            if (typeof(TId) == typeof(string))
            {
                unwrapper = id => id;
            }
            else
            {
                var valueType = ValueTypeInfo.ForType(typeof(TId));
                var unWrapper = valueType.UnWrapper<TId, string>();
                unwrapper = id => unWrapper(id);
            }
        }

        _archiveStreamIdUnwrappers = _archiveStreamIdUnwrappers.AddOrUpdate(typeof(TId), unwrapper);
        return unwrapper;
    }

    //TODO fix in IProjectionStorage
    public Task<TDoc?> LoadAsync(TId id, CancellationToken cancellation)
    {
        // #4667 Phase 2 — see LoadManyAsync above for rationale.
        return ((IMartenSession)_session).Options.EventGraph.UseIdentityMapForAggregates
            ? _storage.LoadAsync(id, _session, cancellation)
            : readsInsideTheSessionTransaction()
                ? _session.QueryStorageFor<TDoc, TId>().LoadAsync(id, _session, cancellation)
                : _storage.LoadProjectedAsync(id, _session.Database, TenantId, cancellation);
    }

    /// <summary>
    ///     #6411: true when the session holds a transaction that outlives each SaveChangesAsync(), so a baseline
    ///     read on another connection would miss this session's earlier, uncommitted writes. Never for the async
    ///     daemon's sessions, whose parallel slice workers must not share one connection (#4667).
    /// </summary>
    private bool readsInsideTheSessionTransaction()
        => _session is not ProjectionDocumentSession && _session.HasSurvivingTransaction;
}
