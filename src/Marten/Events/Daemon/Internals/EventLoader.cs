using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Archiving;
using Marten.Exceptions;
using Marten.Internal.Sessions;
using Marten.Linq.Selectors;
using Marten.Services;
using Marten.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Events.Daemon.Internals;

/// <summary>
/// Adaptive event loader that uses progressively simpler fallback strategies
/// when the primary query times out. This handles the case where projections
/// filter on a small subset of event types with large sequence gaps between
/// matching events.
///
/// Strategy progression on timeout:
/// 1. Normal: seq_id range + type filter (standard query)
/// 2. Skip-ahead: find the first seq_id matching the type filter, then fetch from there
/// 3. Window-step: advance through the sequence in fixed windows until events are found
/// </summary>
/// <remarks>
/// <para>
/// This does not derive from <c>Weasel.Storage.EventLoaderBase</c>, which Polecat and Fisher use (marten#6471).
/// The base could host the strategies above: its <c>LoadAsync</c> is virtual, its protected reads are this class's
/// normal, skip-ahead and window-step reads, and <c>EventLoaderOptions.TenantId</c> carries the per-tenant rebuild
/// scope (#4596). The reason it is not used is where the command runs.
/// </para>
/// <para>
/// The base opens a <c>DbConnection</c> and executes the command itself. This class reads every page through a
/// <see cref="QuerySession"/>, which gives it three things the base would not: a read from the primary (#5888),
/// because the page is read against a high-water mark taken there; the store's resilience pipeline, which is the
/// only retry on a page read since #5587 emptied the pipeline handed to <c>ResilientEventLoader</c>; and the
/// session's connection lifetime, which the stored-tag hydration (#6003) uses too. The base's page parameters
/// also carry a <c>DbType</c> only, where the filters here bind an <c>NpgsqlDbType</c>.
/// </para>
/// <para>
/// Keep this class in step with the base by hand: when a fix lands there, check whether it applies here. It has
/// the base's window ceiling (#5239), LIMIT 1 probe (#5277), page floor (#5501) and skipped-batch ceiling
/// (jasperfx#667, below). Moving onto the base means first deciding where page-read retries live.
/// </para>
/// <para>
/// Every row the loader reads and does not keep, whether it is parked or skipped under
/// <c>SkipUnknownEvents</c> or <c>SkipSerializationErrors</c>, sets
/// <see cref="EventPage.LastObservedSequence" /> from the row's own <c>seq_id</c> column. When a whole
/// batch is skipped the page has no event to take its ceiling from, and without that value
/// <see cref="EventPage.CalculateCeiling" /> falls back to the high-water mark (or the window ceiling),
/// claiming progress past rows the LIMIT stopped the query from reading (jasperfx#667). The sequence is
/// read from the reader rather than the exception, because <see cref="UnknownEventTypeException" />
/// reports <c>-1</c> when its throw site had no row in hand. JasperFx ignores a value at or below the
/// page floor, so a sequence that cannot be read leaves the old behaviour for that page.
/// </para>
/// </remarks>
internal sealed class EventLoader: IEventLoader
{
    private readonly int _aggregateIndex;
    private readonly int _sequenceIndex;
    private readonly int _batchSize;
    private readonly NpgsqlParameter _ceiling;
    private readonly NpgsqlCommand _command;
    private readonly NpgsqlParameter _floor;
    private readonly IEventStorage _storage;
    private readonly DocumentStore _store;
    private readonly ISqlFragment[] _filters;
    private readonly string _schemaName;
    private readonly bool _hasTypeFilter;
    private readonly bool _hasEventTypeIndex;
    private readonly bool _includeArchivedEvents;

    /// <summary>
    /// #5277: whether the skip-ahead probe has to join <c>mt_streams</c> at all. Only
    /// <see cref="AggregateTypeFilter"/> emits a predicate against the <c>s</c> alias
    /// ("s.type = ?", see #4744); every other filter Marten builds is on <c>d</c> alone, and
    /// <c>mt_events.stream_id</c> is a foreign key into <c>mt_streams</c>, so for those the join
    /// matches every row and only costs work. Postgres does not eliminate provably-redundant
    /// inner joins on its own.
    /// </summary>
    private readonly bool _skipAheadJoinsStreams;

    // Adaptive strategy state
    private LoadStrategy _currentStrategy = LoadStrategy.Normal;

    private enum LoadStrategy
    {
        Normal,
        SkipAhead,
        WindowStep
    }

    /// <summary>
    /// #4596 Phase 2c — per-tenant rebuild scoping. Non-null on a per-tenant
    /// rebuild shard (<c>ShardName.TenantId != null</c>) when the store opted
    /// into <see cref="Marten.Events.IEventStoreOptions.UseTenantPartitionedEvents"/>;
    /// null on the store-global continuous shard (today's only flavor when the
    /// flag is off). When set, both the normal SELECT and the SkipAhead MIN
    /// fallback prepend a literal <c>d.tenant_id = '{tenantId}'</c> predicate
    /// so Postgres partition-prunes <c>mt_events</c> to one partition AND the
    /// per-tenant execution never sees another tenant's events — which would
    /// otherwise route document writes via <see cref="IEvent.TenantId"/> to
    /// the wrong tenant on a rebuild for someone else.
    /// </summary>
    public string? TenantFilterValue { get; }

    public EventLoader(DocumentStore store, MartenDatabase database, AsyncOptions options, ISqlFragment[] filters)
        : this(store, database, options, filters, includeArchivedEvents: false, shardName: null)
    {
    }

    public EventLoader(DocumentStore store, MartenDatabase database, AsyncOptions options, ISqlFragment[] filters,
        bool includeArchivedEvents)
        : this(store, database, options, filters, includeArchivedEvents, shardName: null)
    {
    }

    public EventLoader(DocumentStore store, MartenDatabase database, AsyncOptions options, ISqlFragment[] filters,
        ShardName? shardName)
        : this(store, database, options, filters, includeArchivedEvents: false, shardName)
    {
    }

    public EventLoader(DocumentStore store, MartenDatabase database, AsyncOptions options, ISqlFragment[] filters,
        bool includeArchivedEvents, ShardName? shardName)
    {
        _store = store;
        Database = database;
        _filters = filters;

        _storage = (IEventStorage)store.Options.Providers.StorageFor<IEvent>().QueryOnly;
        _batchSize = options.BatchSize;
        _schemaName = store.Options.Events.DatabaseSchemaName;

        // marten#6005: the streams of one shard can be as sparse as an event type, and the fallbacks help as much
        _hasTypeFilter = filters.Any(x => x is EventTypeFilter or SliceRangeFilter);
        _hasEventTypeIndex = store.Options.EventGraph.EnableEventTypeIndex;
        _includeArchivedEvents = includeArchivedEvents;
        _skipAheadJoinsStreams = filters.OfType<AggregateTypeFilter>().Any();

        TenantFilterValue = (shardName?.TenantId != null && store.Options.Events.UseTenantPartitionedEvents)
            ? shardName!.TenantId
            : null;

        var builder = new CommandBuilder();
        builder.Append($"select {_storage.SelectFields().Select(x => "d." + x).Join(", ")}, s.type as stream_type");
        builder.Append(
            $" from {_schemaName}.mt_events as d inner join {_schemaName}.mt_streams as s on d.stream_id = s.id");

        if (_store.Options.Events.TenancyStyle == TenancyStyle.Conjoined)
        {
            builder.Append(" and d.tenant_id = s.tenant_id");
        }

        if (_store.Options.Events.UseArchivedStreamPartitioning && !includeArchivedEvents)
        {
            // #4745: when archived streams live in their own partition of mt_streams,
            // constrain the join so the planner can partition-prune the archived
            // mt_streams partition (the active partition is all the daemon needs).
            // When IncludeArchivedEvents is true, the daemon explicitly needs both
            // active and archived stream partitions, so do not add this predicate.
            // The event-row predicate (d.is_archived = false) only prunes the
            // mt_events archived partition; without this the planner must scan both
            // mt_streams partitions to resolve the join. Gated to the partitioned
            // case only: unpartitioned, this predicate buys no pruning (the join
            // already resolves each event to one stream row by primary key), so we
            // keep the SQL minimal — mirroring the TenantFilterValue convention
            // above of only injecting a literal predicate that earns its pruning.
            builder.Append($" and s.{IsArchivedColumn.ColumnName} = FALSE");
        }

        var parameters = builder.AppendWithParameters(" where d.seq_id > ? and d.seq_id <= ?");
        _floor = parameters[0];
        _ceiling = parameters[1];
        _floor.NpgsqlDbType = _ceiling.NpgsqlDbType = NpgsqlDbType.Bigint;

        if (TenantFilterValue != null)
        {
            // Literal (not parameterized) so the Postgres planner partition-prunes
            // mt_events at plan time. The tenant id is normally a Marten-registered
            // partition suffix validated against AdvancedOperations.AssertValidPostgresqlIdentifiers
            // (letters, digits, underscores), but escape embedded single quotes as
            // defense-in-depth — an escaped literal still prunes at plan time.
            builder.Append(" and d.tenant_id = '");
            builder.Append(TenantFilterValue.Replace("'", "''"));
            builder.Append("'");
        }

        foreach (var filter in filters)
        {
            builder.Append(" and ");
            filter.Apply(builder);
        }

        builder.Append(" order by d.seq_id limit ");
        builder.Append(_batchSize);

        _command = builder.Compile();
        _aggregateIndex = _storage.SelectFields().Length;
        _sequenceIndex = Array.IndexOf(_storage.SelectFields(), "seq_id");
    }

    public IMartenDatabase Database { get; }

    /// <summary>
    /// marten#6003: read the stored DCB tags of every loaded event, for a projection that groups by them
    /// (<c>IdentityFromTag&lt;TTag&gt;()</c> sets <see cref="EventFilterable.IncludeEventTags" />).
    /// </summary>
    internal bool IncludeEventTags { get; init; }

    // Exposed for regression tests that assert the generated fetch SQL (e.g. the
    // #4745 archived-stream-partition pruning predicate). Not used at runtime.
    internal string CommandText => _command.CommandText;

    /// <summary>
    /// #5888: every page is read against a high-water mark the daemon took on the PRIMARY, so the page
    /// has to come from the primary too. A plain QuerySession follows ReadSessionPreference, and a
    /// lagging standby returns a short page whose ceiling is the high-water mark -- progression then
    /// moves past events the standby has not replayed, and they are never projected.
    /// </summary>
    private QuerySession openSession()
    {
        var options = SessionOptions.ForDatabase(Database);
        options.ReadFromPrimary = true;
        return (QuerySession)_store.QuerySession(options);
    }

    public async Task<EventPage> LoadAsync(EventRequest request, CancellationToken token)
    {
        try
        {
            return _currentStrategy switch
            {
                LoadStrategy.SkipAhead => await loadWithSkipAheadAsync(request, token).ConfigureAwait(false),
                LoadStrategy.WindowStep => await loadWithWindowStepAsync(request, token).ConfigureAwait(false),
                _ => await loadNormalAsync(request, token).ConfigureAwait(false)
            };
        }
        // #4720: a deliberate daemon shutdown cancels this token and surfaces as an
        // OperationCanceledException — do not treat that as a query timeout and escalate;
        // let it propagate so the shard stops cleanly.
        catch (Exception ex) when (!token.IsCancellationRequested && isTimeoutException(ex))
        {
            // Only escalate strategy if we have a type filter (otherwise the timeout is from something else).
            // #4720: escalate regardless of whether the (type, seq_id) event-type index is enabled. That
            // composite index cannot serve a multi-type, globally seq_id-ordered LIMIT query, so the normal
            // query can still time out with the index present — the flag now only governs the advisory text.
            if (_hasTypeFilter)
            {
                var nextStrategy = _currentStrategy switch
                {
                    LoadStrategy.Normal => LoadStrategy.SkipAhead,
                    LoadStrategy.SkipAhead => LoadStrategy.WindowStep,
                    _ => LoadStrategy.WindowStep
                };

                if (_hasEventTypeIndex)
                {
                    request.Runtime?.Logger.LogWarning(
                        "Event loading timed out with {Strategy} strategy for range [{Floor}, {Ceiling}]. " +
                        "Falling back to {NextStrategy}.",
                        _currentStrategy, request.Floor, request.HighWater, nextStrategy);
                }
                else
                {
                    request.Runtime?.Logger.LogWarning(
                        "Event loading timed out with {Strategy} strategy for range [{Floor}, {Ceiling}]. " +
                        "Falling back to {NextStrategy}. Consider enabling opts.Events.EnableEventTypeIndex for better performance.",
                        _currentStrategy, request.Floor, request.HighWater, nextStrategy);
                }

                _currentStrategy = nextStrategy;

                // Retry with the next strategy
                return _currentStrategy switch
                {
                    LoadStrategy.SkipAhead => await loadWithSkipAheadAsync(request, token).ConfigureAwait(false),
                    LoadStrategy.WindowStep => await loadWithWindowStepAsync(request, token).ConfigureAwait(false),
                    _ => throw new InvalidOperationException("Unexpected adaptive load strategy")
                };
            }

            throw;
        }
    }

    /// <summary>
    /// Standard query: seq_id range + type filter + ORDER BY seq_id LIMIT batch_size
    /// </summary>
    private async Task<EventPage> loadNormalAsync(EventRequest request, CancellationToken token,
        long? pageFloor = null)
    {
        // #5501: skip-ahead runs its query from an ADJUSTED floor (just before the first matching
        // event) but the page has to keep reporting the floor the caller asked for. JasperFx turns
        // page.Floor into EventRange.SequenceFloor, which is the key of the store's optimistic
        // progression update -- "set last_seq_id = ceiling where last_seq_id = floor". The stored
        // last_seq_id is still the requested floor, so an adjusted floor matches no rows. The
        // window-step loader already keeps the original floor for the same reason.
        var page = new EventPage(pageFloor ?? request.Floor);

        await using var session = openSession();
        _floor.Value = request.Floor;
        _ceiling.Value = request.HighWater;

        var skippedEvents = 0;
        var runtime = request.Runtime;

        await using var reader = await session.ExecuteReaderAsync(_command, token).ConfigureAwait(false);
        try
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                try
                {
                    var @event = await ((ISelector<IEvent>)_storage).ResolveAsync(reader, token).ConfigureAwait(false);

                    if (!await reader.IsDBNullAsync(_aggregateIndex, token).ConfigureAwait(false))
                    {
                        @event.AggregateTypeName =
                            await reader.GetFieldValueAsync<string>(_aggregateIndex, token).ConfigureAwait(false);
                    }

                    page.Add(@event);
                }
                catch (UnknownEventTypeException e)
                {
                    if (request.ErrorOptions.SkipUnknownEvents)
                    {
                        runtime.Logger.EventUnknown(e.EventTypeName);
                        await observeSkippedRowAsync(page, reader, token).ConfigureAwait(false);
                        skippedEvents++;
                    }
                    else
                    {
                        throw;
                    }
                }
                catch (EventDeserializationFailureException e)
                {
                    if (request.ParksUnreadableEvents)
                    {
                        // marten#6003: the daemon parks the event's stream instead
                        reportUnreadable(page, e);
                        skippedEvents++;
                    }
                    else if (request.ErrorOptions.SkipSerializationErrors)
                    {
                        runtime.Logger.EventDeserializationException(e.InnerException!.GetType().Name!, e.Sequence);
                        runtime.Logger.EventDeserializationExceptionDebug(e);
                        await runtime.RecordDeadLetterEventAsync(e.ToDeadLetterEvent(request.Name)).ConfigureAwait(false);
                        await observeSkippedRowAsync(page, reader, token).ConfigureAwait(false);
                        skippedEvents++;
                    }
                    else
                    {
                        throw;
                    }
                }
            }
        }
        finally
        {
            await reader.CloseAsync().ConfigureAwait(false);
        }

        page.CalculateCeiling(_batchSize, request.HighWater, skippedEvents);

        if (IncludeEventTags)
        {
            await EventTagHydrator.HydrateAsync(_store.Options.EventGraph, session, page, token).ConfigureAwait(false);
        }

        // If we got results, reset to normal strategy for next batch
        if (page.Count > 0 && _currentStrategy != LoadStrategy.Normal)
        {
            _currentStrategy = LoadStrategy.Normal;
        }

        return page;
    }

    // #4744 test seam: drive the skip-ahead probe directly so a regression test can prove
    // its SQL is valid (the probe must join mt_streams whenever a filter references the s alias,
    // e.g. AggregateTypeFilter's "s.type = ?") without having to provoke a real statement
    // timeout. Not used at runtime.
    internal Task<EventPage> LoadWithSkipAheadAsync(EventRequest request, CancellationToken token)
        => loadWithSkipAheadAsync(request, token);

    // #5239 test seam, same rationale as #4744's above: drive the window-step walk directly so a
    // regression test can assert the ceiling it reports against the window it actually scanned,
    // without having to provoke two real statement timeouts to escalate into it. Not used at runtime.
    internal Task<EventPage> LoadWithWindowStepAsync(EventRequest request, CancellationToken token)
        => loadWithWindowStepAsync(request, token);

    // Exposed for the #5277 SQL-shape regression tests, same rationale as CommandText above:
    // the probe's SQL is built from StoreOptions alone, so its shape can be asserted with no
    // database round-trip. Not used at runtime.
    internal string SkipAheadCommandText => buildSkipAheadCommand(0).CommandText;

    /// <summary>
    /// #5277: find the first matching seq_id after the floor with an ORDER BY … LIMIT 1 rather than
    /// MIN(d.seq_id). The two return the same sequence, but MIN is an aggregate over the whole
    /// filtered set and Postgres only rewrites it into an ordered index scan when its input is a
    /// single relation — joined to mt_streams it degrades to a bitmap heap scan of every remaining
    /// row in the partition. That made this probe O(events after the floor) on the one code path
    /// that exists precisely BECAUSE the store is too large for the normal query. The explicit
    /// ORDER BY … LIMIT 1 keeps the index scan in every shape, joined or not.
    /// </summary>
    private NpgsqlCommand buildSkipAheadCommand(long floor)
    {
        var builder = new CommandBuilder();
        builder.Append($"select d.seq_id from {_schemaName}.mt_events as d");

        // #4744: the probe replays the same _filters as the normal query, and an AggregateTypeFilter
        // (from a projection that filters on stream type) emits "s.type = ?" — without the join that
        // predicate references a missing FROM-clause entry and Postgres throws 42P01. #5277: but
        // that is the ONLY filter referencing s, so join only when one is present. mt_events.stream_id
        // is a foreign key into mt_streams, so otherwise the join matches every row and buys nothing.
        if (_skipAheadJoinsStreams)
        {
            builder.Append($" inner join {_schemaName}.mt_streams as s on d.stream_id = s.id");

            if (_store.Options.Events.TenancyStyle == TenancyStyle.Conjoined)
            {
                builder.Append(" and d.tenant_id = s.tenant_id");
            }

            if (_store.Options.Events.UseArchivedStreamPartitioning && !_includeArchivedEvents)
            {
                // #5277: the same pruning predicate #4745 gave the normal query. Without it the
                // planner has to visit the archived mt_streams partition on every row the probe
                // walks; the event-row predicate only prunes mt_events.
                builder.Append($" and s.{IsArchivedColumn.ColumnName} = FALSE");
            }
        }

        builder.Append(" where d.seq_id > ");
        builder.AppendParameter(floor, NpgsqlDbType.Bigint);

        if (TenantFilterValue != null)
        {
            // Same per-tenant scoping the normal SELECT applies (see TenantFilterValue
            // doc) — partition-prunes mt_events so the probe doesn't scan other tenants'
            // events looking for the next match.
            builder.Append(" and d.tenant_id = '");
            builder.Append(TenantFilterValue.Replace("'", "''"));
            builder.Append("'");
        }

        foreach (var filter in _filters)
        {
            builder.Append(" and ");
            filter.Apply(builder);
        }

        builder.Append(" order by d.seq_id limit 1");

        return builder.Compile();
    }

    /// <summary>
    /// Skip-ahead strategy: find the first seq_id matching the type filter after the floor,
    /// then run the normal query starting from there. Avoids scanning non-matching events.
    /// </summary>
    private async Task<EventPage> loadWithSkipAheadAsync(EventRequest request, CancellationToken token)
    {
        await using var session = openSession();

        var probeCommand = buildSkipAheadCommand(request.Floor);
        long? nextMatchingSeqId;

        await using (var reader = await session.ExecuteReaderAsync(probeCommand, token).ConfigureAwait(false))
        {
            // LIMIT 1, so "no row" is the no-match answer. MIN() returned a single NULL row for that
            // case and the old code tested IsDBNull; d.seq_id is NOT NULL, so there is nothing to test.
            nextMatchingSeqId = await reader.ReadAsync(token).ConfigureAwait(false)
                ? reader.GetInt64(0)
                : null;
            await reader.CloseAsync().ConfigureAwait(false);
        }

        if (nextMatchingSeqId == null)
        {
            // No matching events at all — return empty page at high water mark
            var emptyPage = new EventPage(request.Floor);
            emptyPage.CalculateCeiling(_batchSize, request.HighWater, 0);
            return emptyPage;
        }

        // Now load starting just before the found event
        var adjustedRequest = new EventRequest
        {
            Floor = nextMatchingSeqId.Value - 1,
            HighWater = request.HighWater,
            BatchSize = request.BatchSize,
            ErrorOptions = request.ErrorOptions,
            Runtime = request.Runtime,
            Name = request.Name,
            ParksUnreadableEvents = request.ParksUnreadableEvents
        };

        _floor.Value = adjustedRequest.Floor;
        _ceiling.Value = adjustedRequest.HighWater;

        // Use the normal loading path with the adjusted floor for the QUERY, but report the page
        // against the floor the caller asked for (#5501).
        return await loadNormalAsync(adjustedRequest, token, request.Floor).ConfigureAwait(false);
    }

    /// <summary>
    /// Window-step strategy: advance through the sequence in fixed windows until
    /// matching events are found. Each window is small enough to avoid timeouts.
    /// </summary>
    private async Task<EventPage> loadWithWindowStepAsync(EventRequest request, CancellationToken token)
    {
        const long windowSize = 10_000;
        var currentFloor = request.Floor;
        var highWater = request.HighWater;

        while (currentFloor < highWater)
        {
            var windowCeiling = Math.Min(currentFloor + windowSize, highWater);

            _floor.Value = currentFloor;
            _ceiling.Value = windowCeiling;

            await using var session = openSession();
            var page = new EventPage(request.Floor); // Use original floor for page tracking

            // #5239: both counters exist to keep the page's ceiling honest about what this window
            // actually scanned. skippedEvents mirrors loadNormalAsync so a window that filled the
            // batch partly with skips is still recognized as full; rowsRead is what decides whether
            // it is safe to advance past windowCeiling at all (see below).
            var skippedEvents = 0;
            var rowsRead = 0;

            await using var reader = await session.ExecuteReaderAsync(_command, token).ConfigureAwait(false);
            try
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    rowsRead++;

                    try
                    {
                        var @event = await ((ISelector<IEvent>)_storage).ResolveAsync(reader, token).ConfigureAwait(false);

                        if (!await reader.IsDBNullAsync(_aggregateIndex, token).ConfigureAwait(false))
                        {
                            @event.AggregateTypeName =
                                await reader.GetFieldValueAsync<string>(_aggregateIndex, token).ConfigureAwait(false);
                        }

                        page.Add(@event);
                    }
                    catch (UnknownEventTypeException e)
                    {
                        if (request.ErrorOptions.SkipUnknownEvents)
                        {
                            request.Runtime.Logger.EventUnknown(e.EventTypeName);
                            await observeSkippedRowAsync(page, reader, token).ConfigureAwait(false);
                            skippedEvents++;
                        }
                        else { throw; }
                    }
                    catch (EventDeserializationFailureException e)
                    {
                        if (request.ParksUnreadableEvents)
                        {
                            // marten#6003: the daemon parks the event's stream instead
                            reportUnreadable(page, e);
                            skippedEvents++;
                        }
                        else if (request.ErrorOptions.SkipSerializationErrors)
                        {
                            request.Runtime.Logger.EventDeserializationException(e.InnerException!.GetType().Name!, e.Sequence);
                            await request.Runtime.RecordDeadLetterEventAsync(e.ToDeadLetterEvent(request.Name)).ConfigureAwait(false);
                            await observeSkippedRowAsync(page, reader, token).ConfigureAwait(false);
                            skippedEvents++;
                        }
                        else { throw; }
                    }
                }
            }
            finally
            {
                await reader.CloseAsync().ConfigureAwait(false);
            }

            // #5239: return on any row read, not just on a row that made it into the page. A window
            // whose rows were all skipped (unknown type / deserialization failure) may have had the
            // LIMIT truncate matching events further up the same window, so advancing past
            // windowCeiling here would drop them exactly as the ceiling bug below did.
            if (rowsRead > 0)
            {
                // #5239: windowCeiling, NOT highWater. The SELECT above is bounded by
                // (currentFloor, windowCeiling], so that — not the full high-water mark — is the
                // most this page can claim to have scanned. CalculateCeiling's contract is "if the
                // page did not fill the batch, the query exhausted everything up to this bound";
                // passing highWater asserted an exhaustion that never happened, and since the
                // consumer writes Ceiling as durable projection progress, every matching event
                // between windowCeiling and highWater was skipped permanently. A window returning
                // fewer than _batchSize events is the ordinary case here — the window is 10,000
                // sequence numbers wide and this strategy exists because matching events are
                // sparse — so that was the common path, not an edge case.
                //
                // The full-batch branch stays correct either way, since Last().Sequence is always
                // <= windowCeiling. Leaving (windowCeiling, highWater] for the next pass is the
                // intended behaviour of a stepping strategy.
                page.CalculateCeiling(_batchSize, windowCeiling, skippedEvents);

                if (IncludeEventTags)
                {
                    await EventTagHydrator.HydrateAsync(_store.Options.EventGraph, session, page, token)
                        .ConfigureAwait(false);
                }

                // Found events — reset strategy for next batch
                _currentStrategy = LoadStrategy.Normal;
                return page;
            }

            // The window returned no rows at all, so nothing in it was elided by the LIMIT and it
            // is safe to step over.
            currentFloor = windowCeiling;
        }

        // Exhausted the entire range with no matching events. highWater is correct here, unlike in
        // the loop above: the walk really did scan every window between request.Floor and it.
        var emptyPage = new EventPage(request.Floor);
        emptyPage.CalculateCeiling(_batchSize, highWater, 0);
        return emptyPage;
    }

    // marten#6003: an event the store can't deserialize, reported with the row's stream and tenant (which
    // EventDocumentStorage reads before it gives up) so the daemon can park the stream
    private static void reportUnreadable(EventPage page, EventDeserializationFailureException e)
    {
        page.AddUnreadable(new UnreadableEvent(e.Sequence, e.StreamId == Guid.Empty ? null : e.StreamId,
            e.StreamKey, e.TenantId, e.EventTypeName, e));
        page.LastObservedSequence = e.Sequence;
    }

    // jasperfx#667: a skipped row still counts as read, so a batch skipped from end to end can claim the
    // last row it read instead of the high-water mark. The sequence comes from the row, not the exception
    // (see the remarks on this class). Best effort: this runs on a failure path, and a sequence that
    // cannot be read leaves the page as it was, which JasperFx answers with the old fallback.
    private async Task observeSkippedRowAsync(EventPage page, DbDataReader reader, CancellationToken token)
    {
        if (_sequenceIndex < 0) return;

        try
        {
            page.LastObservedSequence =
                await reader.GetFieldValueAsync<long>(_sequenceIndex, token).ConfigureAwait(false);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // Leave LastObservedSequence where it was rather than replace the skip with a new failure
        }
    }

    // internal (not private) so the #4720 regression test can assert the chain-walking directly.
    internal static bool isTimeoutException(Exception? ex)
    {
        // #4720: a query timeout does not always arrive as a bare NpgsqlException. Marten's
        // AutoClosingLifetime catches the original exception and re-throws it through
        // MartenExceptionTransformer, which wraps any NpgsqlException into a MartenCommandException
        // (which is NOT an NpgsqlException) before it reaches this catch filter. Inspecting only the
        // outermost exception therefore missed every wrapped timeout and the adaptive fallback never
        // engaged. Walk the whole inner-exception chain instead.
        //
        // Note: the bare TimeoutException arm subsumes the old "NpgsqlException { InnerException:
        // TimeoutException }" case once we walk inner exceptions.
        while (ex is not null)
        {
            if (ex is NpgsqlException { SqlState: "57014" } // query_canceled (statement timeout)
                or TimeoutException
                or OperationCanceledException)
            {
                return true;
            }

            ex = ex.InnerException;
        }

        return false;
    }
}

internal static partial class Log
{
    [LoggerMessage(LogLevel.Warning, "Skipping unknown event type '{EventTypeName}'")]
    public static partial void EventUnknown(this ILogger logger, string eventTypeName);

    [LoggerMessage(LogLevel.Warning,"Suppressed Serialization exception of type {ExceptionName} occured whilst loading event at sequence {Sequence}. Enable debug logging or disable SkipSerializationErrors for full stack trace.")]
    public static partial void EventDeserializationException(this ILogger logger, string exceptionName, long sequence);

    [LoggerMessage(LogLevel.Debug)]
    public static partial void EventDeserializationExceptionDebug(this ILogger logger, Exception exception);
}
