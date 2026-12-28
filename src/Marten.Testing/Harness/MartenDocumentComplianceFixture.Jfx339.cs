using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Documents;
using Marten.Services.BatchQuerying;
using Npgsql;
using Weasel.Core;
using NpgsqlTypes;

namespace Marten.Testing.Harness;

/// <summary>
///     marten#6477: the flags and seams of the shared document facts that came with JasperFx 3.39.
/// </summary>
public partial class MartenDocumentComplianceFixture
{
    // ---- jasperfx#1503: version-checked deletes and expected-version assertions -----------------------------------

    public override bool SupportsVersionCheckedDeletes => true;

    public override bool SupportsExpectedVersionAssertions => true;

    public override void DeleteExpectedVersion<T>(IDocumentWriteOperations session, object id, Guid version)
        => ((IDocumentOperations)session).DeleteExpectedVersion<T>(id, version);

    public override void DeleteEntityExpectedVersion<T>(IDocumentWriteOperations session, T entity, Guid version)
        => ((IDocumentOperations)session).DeleteExpectedVersion(entity, version);

    public override void DeleteExpectedRevision<T>(IDocumentWriteOperations session, object id, long revision)
        => ((IDocumentOperations)session).DeleteExpectedRevision<T>(id, revision);

    public override void DeleteEntityExpectedRevision<T>(IDocumentWriteOperations session, T entity, long revision)
        => ((IDocumentOperations)session).DeleteExpectedRevision(entity, revision);

    public override void AssertExpectedVersion<T>(IDocumentWriteOperations session, object id, Guid version)
        => ((IDocumentOperations)session).AssertExpectedVersion<T>(id, version);

    public override void AssertEntityExpectedVersion<T>(IDocumentWriteOperations session, T entity, Guid version)
        => ((IDocumentOperations)session).AssertExpectedVersion(entity, version);

    public override void AssertExpectedRevision<T>(IDocumentWriteOperations session, object id, long revision)
        => ((IDocumentOperations)session).AssertExpectedRevision<T>(id, revision);

    // ---- jasperfx#1522: batches, bulk inserts, tracked sessions and Include ---------------------------------------

    /// <summary>
    ///     Marten translates a comparison of the payload against its search-only <c>bytea</c> field, so it leaves this
    ///     off.
    /// </summary>
    public override bool RefusesBinaryPayloadComparisons => false;

    public override bool SupportsBatchedDocumentQueries => true;

    public override IComplianceDocumentBatch CreateDocumentBatch(IDocumentReadOperations session)
        => new MartenComplianceDocumentBatch(((IQuerySession)session).CreateBatchQuery());

    public override bool SupportsBulkInsert => true;

    public override Task BulkInsertAsync<T>(IReadOnlyCollection<T> documents, bool overwriteExisting,
        string? tenantId, CancellationToken token)
    {
        var mode = overwriteExisting ? BulkInsertMode.OverwriteExisting : BulkInsertMode.InsertsOnly;
        return tenantId == null
            ? _store.BulkInsertAsync(documents, mode, cancellation: token)
            : _store.BulkInsertAsync(tenantId, documents, mode, cancellation: token);
    }

    public override bool SupportsIdentityMapSessions => true;

    public override IDocumentSessionOperations IdentitySession() => _store.IdentitySession();

    public override bool SupportsDirtyTrackedSessions => true;

    public override IDocumentSessionOperations DirtyTrackedSession() => _store.DirtyTrackedSession();

    public override bool SupportsInclude => true;

    public override async Task<IReadOnlyList<T>> QueryWithIncludeAsync<T, TIncluded>(IDocumentReadOperations session,
        Expression<Func<T, object>> idSource, Action<TIncluded> callback, CancellationToken token)
        => await ((IQuerySession)session).Query<T>().Include(idSource, callback).ToListAsync(token)
            .ConfigureAwait(false);

    // ---- jasperfx#1502: reads through a tenant view ---------------------------------------------------------------

    /// <summary>
    ///     <c>ForTenant()</c> hands back Marten's <c>ITenantOperations</c>, whose <c>LoadAsync</c> and <c>Query</c> read
    ///     that tenant, through the parent session's identity map and version tracking for that tenant.
    /// </summary>
    public override bool SupportsTenantScopedReads => true;

    // ---- jasperfx#1523: indexing into document arrays -------------------------------------------------------------

    public override bool ReadsAnIndexPastTheEndAsMissing => true;

    public override bool SelectsAnIndexPastTheEndAsDefault => true;

    /// <summary>PostgreSQL sorts a missing element, a NULL, after every value in ascending order.</summary>
    public override ComplianceMissingValueOrder MissingArrayElementsSort => ComplianceMissingValueOrder.Last;

    // marten#6477: jasperfx#1523 asked Marten to try the three below, which Marten had never tested. All three are on
    // and every fact they gate passes on Marten, so none is a flag decision or a bug to file.
    public override bool SupportsIndexedEnumTimestampAndGuidElements => true;

    public override bool SupportsIndexingACollectionOfAnIndexedChild => true;

    public override bool RefusesAnIndexComputedFromTheDocument => true;

    // ---- jasperfx#1529: C# unions (the facts compile on net11.0 only) ---------------------------------------------

    public override bool SupportsUnionTypes => true;

    public override bool SupportsOverwritingStoredJson => true;

    /// <summary>
    ///     An UPDATE of the stored JSON body, as an earlier version of the application wrote it.
    /// </summary>
    public override async Task OverwriteStoredJsonAsync<T>(object id, string json)
    {
        var table = _store.Options.Storage.MappingFor(typeof(T)).TableName.QualifiedName;

        await using var conn = _store.Storage.Database.CreateConnection();
        await conn.OpenAsync().ConfigureAwait(false);

        await using var command = conn.CreateCommand();
        command.CommandText = $"update {table} set data = :json where id = :id";
        command.Parameters.Add(new NpgsqlParameter("json", NpgsqlDbType.Jsonb) { Value = json });
        command.Parameters.Add(new NpgsqlParameter("id", id));

        var updated = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        if (updated == 0)
        {
            throw new InvalidOperationException($"No stored {typeof(T).Name} has the id {id}");
        }
    }

    private sealed class MartenComplianceDocumentBatch(IBatchedQuery batch): IComplianceDocumentBatch
    {
        public Task<T?> Load<T>(object id) where T : class => batch.Load<T>(id);

        public Task<IReadOnlyList<T>> LoadMany<T>(params object[] ids) where T : class
            => ids switch
            {
                _ when ids.All(x => x is Guid) => batch.LoadMany<T>().ById(ids.Cast<Guid>().ToArray()),
                _ when ids.All(x => x is string) => batch.LoadMany<T>().ById(ids.Cast<string>().ToArray()),
                _ when ids.All(x => x is int) => batch.LoadMany<T>().ById(ids.Cast<int>().ToArray()),
                _ when ids.All(x => x is long) => batch.LoadMany<T>().ById(ids.Cast<long>().ToArray()),
                _ => batch.LoadMany<T>().ById(ids)
            };

        public Task<IReadOnlyList<T>> Query<T>(Expression<Func<T, bool>> filter) where T : class
            => batch.Query<T>().Where(filter).ToList();

        public Task<T?> FirstOrDefault<T>(Expression<Func<T, bool>> filter) where T : class
            => batch.Query<T>().FirstOrDefault(filter);

        public Task ExecuteAsync(CancellationToken token) => batch.Execute(token);
    }
}
