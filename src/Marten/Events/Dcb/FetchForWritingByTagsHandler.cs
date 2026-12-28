#nullable enable
using System;
using System.Text;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten.Internal;
using Marten.Internal.Sessions;
using Marten.Linq.QueryHandlers;
using Marten.Storage;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Dcb;

internal class FetchForWritingByTagsHandler<T>: IQueryHandler<IEventBoundary<T>> where T : class
{
    private readonly DocumentStore _store;
    private readonly EventTagQuery _query;

    // Distinct (TagTable, TagValue) targets for the side-table UPSERT + capture
    // step appended at the tail of ConfigureCommand. Populated there, replayed
    // in HandleAsync so the captured versions land in the same slots the
    // assertion expects. See #4591.
    private List<(string TagTable, string TagValue)>? _versionTargets;

    private string[]? _eventTypeNames;

    public FetchForWritingByTagsHandler(DocumentStore store, EventTagQuery query)
    {
        _store = store;
        _query = query;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        var storage = (EventDocumentStorage)((DocumentSessionBase)session).EventStorage();
        var selectFields = storage.SelectFields();
        var schema = _store.Events.DatabaseSchemaName;

        // #5300: the version capture goes FIRST, ahead of the events SELECT.
        // The two are separate statements, and at READ COMMITTED each statement
        // takes its own snapshot -- so a save that commits while one of them is
        // running is visible to the other but not to it. Capturing after the
        // events read pairs a FRESH version with a STALE aggregate, and the
        // save's `where version = $captured` then matches: the conflict is
        // missed and both appends commit. Capturing first can only pair a STALE
        // version with a fresh aggregate, which fails the assertion -- a
        // spurious conflict the caller retries, never a lost one. Same ordering
        // (and same reason) as FetchAsyncPlan.FetchForWriting, which reads the
        // stream version ahead of the events.
        AppendVersionCapture(builder, (IMartenSession)session);
        builder.StartNewCommand();

        builder.Append("select ");
        for (var f = 0; f < selectFields.Length; f++)
        {
            if (f > 0) builder.Append(", ");
            builder.Append("e.");
            builder.Append(selectFields[f]);
        }

        builder.Append(" from ");
        builder.Append(schema);
        builder.Append(".mt_events e");

        // #6035: the save may count these events again (DcbBoundaryRead), and it has to count exactly the
        // events read here, so both go through one where clause.
        _eventTypeNames = resolveAggregatorEventTypeNames((QuerySession)session);
        DcbBoundaryEventsSql.WriteWhere(builder, _store.Events, _query, session.TenantId, _eventTypeNames);

        builder.Append(" order by e.seq_id");
    }

    private void AppendVersionCapture(ICommandBuilder builder, IMartenSession session)
    {
        var conditions = _query.Conditions;
        var schema = _store.Events.DatabaseSchemaName;

        // Distinct by (TagTable, TagValue) — the side table is keyed by table
        // suffix + canonical string value (see TagValueStringifier). Under the
        // default DcbConflictScope.TagValue that ignores the condition's optional
        // EventType filter, so an appended event of any type carrying the tag value
        // is a conflict. #5887: under TagValueAndEventType a condition naming an
        // event type captures that type's own version instead, which only appends
        // of that type move.
        var scopeByEventType = _store.Events.DcbConflictScope == DcbConflictScope.TagValueAndEventType;
        var targets = new List<(string TagTable, string TagValue)>(conditions.Count);
        var seen = new HashSet<(string, string)>();
        foreach (var condition in conditions)
        {
            var registration = _store.Events.FindTagType(condition.TagType)
                               ?? throw new InvalidOperationException(
                                   $"Tag type '{condition.TagType.Name}' is not registered.");
            var raw = registration.ExtractValue(condition.TagValue);
            var tagValue = TagValueStringifier.Stringify(raw);

            // The same event type name the events SELECT below filters on, so the version checked
            // and the events read always describe the same set of events.
            var tagTable = scopeByEventType && condition.EventType != null
                ? DcbTagVersionKeys.ForEventType(registration.TableSuffix,
                    _store.Events.EventMappingFor(condition.EventType).EventTypeName)
                : registration.TableSuffix;
            var key = (tagTable, tagValue);
            if (seen.Add(key))
            {
                targets.Add(key);
            }
        }

        _versionTargets = targets;

        // #6485: *DEFAULT*'s rows when the events are not conjoined
        var tenantId = DcbTagVersionKeys.TenantFor(_store.Events, session.TenantId);

        // No StartNewCommand here -- this is the handler's FIRST statement, and the
        // batched-query path (CommandExtensions.BuildCommand) already opens a command
        // per handler. A second call back to back would push an empty statement into
        // the batch and shift every NextResultAsync in HandleAsync by one. The
        // boundary between this statement and the events SELECT is opened by the
        // caller instead.

        // Plain SELECT — no INSERT here. The fetch query shares the session
        // connection, and any INSERT-OR-IGNORE here would hold the row lock
        // until SaveChangesAsync, deadlocking concurrent fetchers that all
        // target the same boundary row. Row creation is deferred to
        // DcbTagVersionAssertion's INSERT … ON CONFLICT DO UPDATE WHERE, which
        // runs inside the save transaction where holding the lock is correct.
        //
        // Missing rows return no row from this SELECT; HandleAsync substitutes
        // captured_version = 0, and the save's INSERT path takes care of the
        // first-time create (with concurrent first-time creators racing on the
        // unique-PK constraint, exactly as desired).
        builder.Append("select tag_table, tag_value, version from ");
        builder.Append(schema);
        builder.Append(".mt_dcb_tag_version where tenant_id = ");
        var tenantParam = builder.AppendParameter(tenantId);
        tenantParam.NpgsqlDbType = NpgsqlDbType.Varchar;
        builder.Append(" and (tag_table, tag_value) in (");
        for (var i = 0; i < targets.Count; i++)
        {
            if (i > 0) builder.Append(", ");
            builder.Append("(");
            var tableParam = builder.AppendParameter(targets[i].TagTable);
            tableParam.NpgsqlDbType = NpgsqlDbType.Varchar;
            builder.Append(", ");
            var valueParam = builder.AppendParameter(targets[i].TagValue);
            valueParam.NpgsqlDbType = NpgsqlDbType.Text;
            builder.Append(")");
        }
        builder.Append(")");
    }

    private string[]? resolveAggregatorEventTypeNames(QuerySession session)
    {
        var aggregator = _store.Options.Projections.AggregatorFor<T>(session.Providers);
        if (aggregator is not EventFilterable filterable) return null;

        var includedTypes = filterable.IncludedEventTypes;
        if (includedTypes.Count == 0 || includedTypes.Any(x => x.IsAbstract || x.IsInterface)) return null;

        var additionalAliases = _store.Events.AliasesForEvents(includedTypes);
        return includedTypes
            .Select(x => _store.Events.EventMappingFor(x).Alias)
            .Union(additionalAliases)
            .ToArray();
    }

    public async Task<IEventBoundary<T>> HandleAsync(DbDataReader reader, IStorageSession session,
        CancellationToken token)
    {
        var docSession = (DocumentSessionBase)session;
        var storage = (EventDocumentStorage)docSession.EventStorage();

        // #4591/#5300: FIRST result set is the per-tag captured versions for the side-table
        // assertion. Always present because AppendVersionCapture always runs (any DCB tag
        // query necessarily references at least one tag). It has to be read before the
        // events -- see the ordering note in ConfigureCommand.
        var capturedByKey = await readCapturedVersions(reader, token).ConfigureAwait(false);

        await reader.NextResultAsync(token).ConfigureAwait(false);

        var events = new List<IEvent>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var @event = await storage.ResolveAsync(reader, token).ConfigureAwait(false);
            events.Add(@event);
        }

        var lastSeenSequence = events.Count > 0 ? events.Max(e => e.Sequence) : 0;

        // #6485: the rows' tenant, which is *DEFAULT* when the events are not conjoined. The event reads only use
        // it under conjoined tenancy, where it is the session's.
        var versionTenant = DcbTagVersionKeys.TenantFor(_store.Events, session.TenantId);
        var capturedVersions = buildEntries(capturedByKey, lastSeenSequence, versionTenant);

        T? aggregate = default;
        if (events.Count > 0)
        {
            var aggregator = _store.Options.Projections.AggregatorFor<T>(docSession.Providers);
            if (aggregator == null)
            {
                throw new InvalidOperationException(
                    $"Cannot find an aggregator for type '{typeof(T).Name}'.");
            }

            aggregate = await aggregator.BuildAsync(events, docSession, default, token).ConfigureAwait(false);
        }

        // #5276/#5280: the captured rows are handed to the session, not turned into an operation
        // here. The boundary condition guards an append, so it only belongs in the unit of work if
        // this session appends something -- and every boundary the session reads folds into a single
        // assertion so one row is never asserted twice. See
        // DocumentSessionBase.QueuePendingDcbBoundaryAssertions, which drains this at
        // ProcessEventsAsync time, ahead of the producer-side bumps.
        //
        // #6035: a boundary that read events under a tag with no row also hands over what it read, for the
        // save to count again.
        docSession.CaptureDcbBoundary(capturedVersions,
            DcbBoundaryRead.For(capturedVersions, versionTenant, events.Count, _eventTypeNames));

        // jasperfx#1044: the shared boundary appends through the operations it is handed, which stamp the
        // tenant of the session this fetch ran on (a ForTenant session's own). Marten's former copy put a
        // StreamAction in the work tracker itself and left its TenantId null.
        return new JasperFx.Events.Tags.EventBoundary<T>(docSession.Events, _store.Events, _store.Events.TagTypes,
            aggregate, events);
    }

    private static async Task<Dictionary<(string, string), long>> readCapturedVersions(
        DbDataReader reader, CancellationToken token)
    {
        // SELECT returns only the rows that exist. A missing row means no prior
        // save has touched this tag boundary yet — captured version = 0, and the
        // assertion's INSERT … ON CONFLICT will create the row at save time
        // (with concurrent first-time creators racing on the unique-PK insert).
        var byKey = new Dictionary<(string, string), long>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var tagTable = await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false);
            var tagValue = await reader.GetFieldValueAsync<string>(1, token).ConfigureAwait(false);
            var version = await reader.GetFieldValueAsync<long>(2, token).ConfigureAwait(false);
            byKey[(tagTable, tagValue)] = version;
        }

        return byKey;
    }

    private IReadOnlyList<DcbTagVersionEntry> buildEntries(
        Dictionary<(string, string), long> byKey, long lastSeenSequence, string tenantId)
    {
        var targets = _versionTargets!;
        var entries = new DcbTagVersionEntry[targets.Count];
        for (var i = 0; i < targets.Count; i++)
        {
            var key = (targets[i].TagTable, targets[i].TagValue);
            byKey.TryGetValue(key, out var version);   // missing → version = 0

            // #5280: each row carries the query that captured it, so a merged assertion covering
            // several boundaries still reports the one that actually lost.
            //
            // #6484: and the tenant it was read for -- the version capture selected that tenant's rows
            entries[i] = new DcbTagVersionEntry(targets[i].TagTable, targets[i].TagValue, version,
                _query, lastSeenSequence, tenantId);
        }

        return entries;
    }

    public Task<int> StreamJson(Stream stream, DbDataReader reader, CancellationToken token)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// The events a <c>FetchForWritingByTags</c> boundary reads, as SQL: the fetch selects them, and #6035's
/// <see cref="DcbBoundaryRead"/> counts them again at save time. One where clause for both, so the count can
/// never cover a different set of events from the read.
/// </summary>
internal static class DcbBoundaryEventsSql
{
    public static void WriteWhere(ICommandBuilder builder, EventGraph events, EventTagQuery query, string tenantId,
        string[]? eventTypeNames)
    {
        WriteWhere(builder, events, query, tenantId, eventTypeNames, excludeSkipped: true);
    }

    /// <param name="excludeSkipped">
    /// #6314: false only for the conflict diagnostic, which looks for the event that moved a tag's version,
    /// skipped or not. Every read leaves skipped events out.
    /// </param>
    public static void WriteWhere(ICommandBuilder builder, EventGraph events, EventTagQuery query, string tenantId,
        string[]? eventTypeNames, bool excludeSkipped)
    {
        builder.Append(" where ");
        if (events.DcbStorageMode == DcbStorageMode.HStore)
        {
            HStoreDcbQueryFragment.AppendOrPredicate(builder, events, query.Conditions, "e");
        }
        else
        {
            // #5897: one index probe per condition, combined on seq_id -- see TagTablesDcbQueryFragment
            TagTablesDcbQueryFragment.AppendSeqIdPredicate(builder, events, query.Conditions, "e", tenantId);
        }

        // Filter by tenant_id for conjoined tenancy
        if (events.TenancyStyle == TenancyStyle.Conjoined)
        {
            builder.Append(" and e.tenant_id = ");
            builder.AppendParameter(tenantId);
        }

        // #5677: archived events are excluded, as in every other event query
        builder.Append(" and e.is_archived = false");

        if (excludeSkipped)
        {
            WriteNotSkipped(builder, events);
        }

        // If the aggregator has event type filtering, apply it to limit the returned events
        if (eventTypeNames != null)
        {
            builder.Append(" and e.type = ANY(");
            var parameter = builder.AppendParameter(eventTypeNames);
            parameter.NpgsqlDbType = NpgsqlDbType.Varchar | NpgsqlDbType.Array;
            builder.Append(")");
        }
    }

    /// <summary>
    /// #6314: <c> and e.is_skipped = false</c> when skipped events are left out
    /// (<see cref="EventGraph.EnableEventSkippingInProjectionsOrSubscriptions" />). Every DCB read (tag queries,
    /// <c>AggregateByTagsAsync</c>, the <c>FetchForWritingByTags</c> fold, <c>EventsExistAsync</c>) treats a skipped
    /// event as absent, as <c>FetchForWriting</c> (#6302), the Live plans and the daemon do. The boundary's conflict
    /// check is the tag version side table, which this does not touch.
    /// </summary>
    public static void WriteNotSkipped(ICommandBuilder builder, EventGraph events)
    {
        if (events.EnableEventSkippingInProjectionsOrSubscriptions)
        {
            builder.Append(NotSkippedSql);
        }
    }

    /// <inheritdoc cref="WriteNotSkipped(ICommandBuilder, EventGraph)" />
    public static void WriteNotSkipped(StringBuilder sb, EventGraph events)
    {
        if (events.EnableEventSkippingInProjectionsOrSubscriptions)
        {
            sb.Append(NotSkippedSql);
        }
    }

    private const string NotSkippedSql = " and e.is_skipped = false";

    /// <summary>How many of the events a boundary read are still there.</summary>
    public static void WriteCount(ICommandBuilder builder, EventGraph events, DcbBoundaryRead read)
    {
        builder.Append("select count(*) from ");
        builder.Append(events.DatabaseSchemaName);
        builder.Append(".mt_events e");
        WriteWhere(builder, events, read.Query, read.TenantId, read.EventTypeNames);
        builder.Append(" and e.seq_id <= ");
        builder.AppendParameter(read.LastSeenSequence);
    }
}
