#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     A range of the event sequence that the SQL rebuild of a flat table projection writes without loading its
///     events (#6521)
/// </summary>
internal sealed class FlatTableSqlRange: EventRange
{
    public FlatTableSqlRange(ISubscriptionAgent agent, long floor, long ceiling, FlatTableSqlRebuild rebuild): base(
        agent, floor, ceiling)
    {
        Rebuild = rebuild;

        // The batch that records the progress reads the range's events
        Events = new EventPage(floor);
    }

    public FlatTableSqlRebuild Rebuild { get; }
}

/// <summary>
///     The daemon's execution of a flat table projection. It is the ordinary projection execution, and for a
///     rebuild it offers the SQL rebuild when the projection's mappings can be expressed set-based (#6521).
/// </summary>
internal sealed class FlatTableProjectionExecution: ProjectionExecution<IDocumentOperations, IQuerySession>
{
    private readonly FlatTableProjection _flatTable;

    public FlatTableProjectionExecution(ShardName shardName, FlatTableProjection projection,
        IEventStore<IDocumentOperations, IQuerySession> store, IEventDatabase database, ILogger logger): base(
        shardName, projection.Options, store, database, projection, logger)
    {
        _flatTable = projection;
    }

    public override bool TryBuildReplayExecutor([NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = null;

        if (_store is not DocumentStore store || _database is not MartenDatabase database)
        {
            return false;
        }

        if (!_flatTable.TryBuildSqlRebuild(store, _shardName, out var rebuild, out var reason))
        {
            _logger.LogInformation(
                "The flat table projection {Name} is rebuilt event by event, because {Reason}",
                _shardName.Identity, reason);

            return false;
        }

        executor = new FlatTableReplayExecutor(_flatTable, rebuild, this, store, database, _shardName, _logger);
        return true;
    }

    protected override async Task<IProjectionBatch> buildBatchWithNoSkippingAsync(EventRange range,
        CancellationToken cancellationToken)
    {
        if (range is not FlatTableSqlRange sqlRange)
        {
            return await base.buildBatchWithNoSkippingAsync(range, cancellationToken).ConfigureAwait(false);
        }

        // The batch carries the progress of the range, so the rows and the progress commit together
        var batch = await _store.StartProjectionBatchAsync(range, _database, Mode, _options, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // The table is not tenanted, so every tenant's events are written through one session
            await using var session = batch.SessionForTenant(StorageConstants.DefaultTenantId);
            sqlRange.Rebuild.Queue(session, range.SequenceFloor, range.SequenceCeiling);
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Subscription {Name} failed while creating the SQL rebuild statements for events from {Floor} to {Ceiling}",
                _shardName.Identity, range.SequenceFloor, range.SequenceCeiling);

            await batch.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return batch;
    }
}

/// <summary>
///     Rebuilds a flat table projection in SQL, range by range (#6521).
/// </summary>
/// <remarks>
///     Before the first range, it reads a sample of the events both ways, in SQL and deserialized, and compares
///     what the projection would write. A serializer that stores a member under another name, or in another form,
///     shows there. When the sample differs, or PostgreSQL refuses a statement, the rebuild goes through the events
///     page by page as it did before, and the log says why.
/// </remarks>
internal sealed class FlatTableReplayExecutor: IReplayExecutor
{
    private readonly FlatTableProjection _projection;
    private readonly FlatTableSqlRebuild _rebuild;
    private readonly FlatTableProjectionExecution _execution;
    private readonly DocumentStore _store;
    private readonly MartenDatabase _database;
    private readonly ShardName _shardName;
    private readonly ILogger _logger;

    public FlatTableReplayExecutor(FlatTableProjection projection, FlatTableSqlRebuild rebuild,
        FlatTableProjectionExecution execution, DocumentStore store, MartenDatabase database, ShardName shardName,
        ILogger logger)
    {
        _projection = projection;
        _rebuild = rebuild;
        _execution = execution;
        _store = store;
        _database = database;
        _shardName = shardName;
        _logger = logger;
    }

    /// <summary>
    ///     Null when the last run was a SQL rebuild. Otherwise the reason it went through the events page by page.
    /// </summary>
    internal string? LastFallbackReason { get; private set; }

    /// <summary>
    ///     True when the execution was built for this replay only, and not by the daemon's agent
    /// </summary>
    internal bool OwnsExecution { get; set; }

    public async Task StartAsync(SubscriptionExecutionRequest request, ISubscriptionController controller,
        CancellationToken cancellation)
    {
        try
        {
            await replayAsync(request, controller, cancellation).ConfigureAwait(false);
        }
        finally
        {
            if (OwnsExecution)
            {
                await _execution.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task replayAsync(SubscriptionExecutionRequest request, ISubscriptionController controller,
        CancellationToken cancellation)
    {
        if (controller is not ISubscriptionAgent agent)
        {
            throw new ArgumentException(
                $"{nameof(FlatTableReplayExecutor)} requires the controller to also be an {nameof(ISubscriptionAgent)}",
                nameof(controller));
        }

        _execution.Mode = request.Mode;

        // As the composite replay does: a shard of one tenant replays to its tenant's mark (#4717), any other to
        // the highest sequence of the store
        var ceiling = request.StartingHighWater
                      ?? await _database.FetchHighestEventSequenceNumber(cancellation).ConfigureAwait(false);
        var floor = request.Floor;

        if (ceiling <= floor)
        {
            await controller.MarkSuccessAsync(ceiling).ConfigureAwait(false);
            return;
        }

        var loader = ((IEventStore<IDocumentOperations, IQuerySession>)_store).BuildEventLoader(_database, _logger,
            _projection, _projection.Options, _shardName);

        LastFallbackReason = await verifyAsync(loader, request, agent, floor, ceiling, cancellation)
            .ConfigureAwait(false);

        _projection.LastSqlRebuildFallbackReason = LastFallbackReason;

        if (LastFallbackReason != null)
        {
            _logger.LogWarning(
                "The flat table projection {Name} is rebuilt event by event, because {Reason}",
                _shardName.Identity, LastFallbackReason);

            await replayByPageAsync(loader, request, agent, floor, ceiling, cancellation).ConfigureAwait(false);
            return;
        }

        _logger.LogInformation(
            "Starting the SQL rebuild of the flat table projection {Name} over events {Floor} to {Ceiling}",
            _shardName.Identity, floor, ceiling);

        var size = Math.Max(1, _projection.SqlRebuildRangeSize);

        while (floor < ceiling)
        {
            cancellation.ThrowIfCancellationRequested();

            var top = Math.Min(ceiling, floor + size);
            var range = new FlatTableSqlRange(agent, floor, top, _rebuild);

            await _execution.ProcessRangeAsync(range).ConfigureAwait(false);

            // The execution reports a failed range by pausing or stopping the agent rather than by throwing
            if (agent.Status != AgentStatus.Running)
            {
                _logger.LogWarning(
                    "Stopping the SQL rebuild of the flat table projection {Name} at {Floor}; agent status is {Status}",
                    _shardName.Identity, floor, agent.Status);

                // A range that failed, and not a shard that was stopped. The progress stands at the last range
                // that was written, and the next start or rebuild in this process goes through the events, which
                // can skip or dead letter an event that SQL could not read.
                if (agent.Status == AgentStatus.Paused || agent.Failure != null)
                {
                    _projection.SqlRebuildFailure =
                        $"the SQL rebuild failed for the events {floor} to {top}{(agent.Failure?.Message is { } message ? ": " + message : string.Empty)}";
                }

                return;
            }

            Interlocked.Increment(ref _projection.SqlRebuildRangesWritten);
            floor = top;
        }
    }

    // The rebuild as it was before: every page of events through the projection. The same loop as the composite
    // replay's.
    private async Task replayByPageAsync(IEventLoader loader, SubscriptionExecutionRequest request,
        ISubscriptionAgent agent, long floor, long ceiling, CancellationToken cancellation)
    {
        var batchSize = _projection.Options.BatchSize;

        while (floor < ceiling)
        {
            cancellation.ThrowIfCancellationRequested();

            var governor = agent.TenantLoadGovernor;
            if (governor != null && !await governor.ReserveAsync(batchSize, cancellation).ConfigureAwait(false))
            {
                cancellation.ThrowIfCancellationRequested();
                return;
            }

            try
            {
                var page = await loader.LoadAsync(eventRequest(request, agent, floor, ceiling, batchSize), cancellation)
                    .ConfigureAwait(false);
                page.HighWaterMark = ceiling;

                if (page.Count == 0)
                {
                    // Commit the empty range so that the stored progress moves to the ceiling
                    await _execution.ProcessRangeAsync(new EventRange(agent, page.Floor, ceiling) { Events = page })
                        .ConfigureAwait(false);
                    break;
                }

                await _execution.ProcessRangeAsync(new EventRange(agent, page.Floor, page.Ceiling) { Events = page })
                    .ConfigureAwait(false);

                if (agent.Status != AgentStatus.Running)
                {
                    return;
                }

                floor = page.Ceiling;
            }
            finally
            {
                governor?.Release(batchSize);
            }
        }
    }

    private EventRequest eventRequest(SubscriptionExecutionRequest request, ISubscriptionAgent agent, long floor,
        long ceiling, int batchSize)
    {
        return new EventRequest
        {
            Floor = floor,
            HighWater = ceiling,
            BatchSize = batchSize,
            Name = _shardName,
            ErrorOptions = request.ErrorHandling,
            Runtime = request.Runtime,
            Metrics = agent.Metrics
        };
    }

    /// <summary>
    ///     Null when PostgreSQL accepts the statements and a sample of the events reads the same in SQL as
    ///     deserialized. Otherwise what differs.
    /// </summary>
    private async Task<string?> verifyAsync(IEventLoader loader, SubscriptionExecutionRequest request,
        ISubscriptionAgent agent, long floor, long ceiling, CancellationToken cancellation)
    {
        try
        {
            await using var conn = _database.CreateConnection();
            await conn.OpenAsync(cancellation).ConfigureAwait(false);

            // PostgreSQL plans each statement without running it, which finds a value that does not fit its column
            foreach (var builder in _rebuild.BuildCommands(floor, ceiling))
            {
                var command = builder.Compile();
                command.CommandText = "EXPLAIN " + command.CommandText;
                command.Connection = conn;

                try
                {
                    await command.ExecuteNonQueryAsync(cancellation).ConfigureAwait(false);
                }
                catch (PostgresException e)
                {
                    return $"PostgreSQL refused a statement of the SQL rebuild: {e.MessageText}";
                }
            }

            if (_rebuild.ReadValues.Count == 0)
            {
                return null;
            }

            // The first events of the range and the last
            var batchSize = Math.Clamp(_projection.Options.BatchSize, 1, 500);
            var sample = new List<IEvent>();
            sample.AddRange(await loader.LoadAsync(eventRequest(request, agent, floor, ceiling, batchSize), cancellation)
                .ConfigureAwait(false));

            var tail = ceiling - 10000;
            if (sample.Count == batchSize && tail > sample[^1].Sequence)
            {
                sample.AddRange(await loader
                    .LoadAsync(eventRequest(request, agent, tail, ceiling, batchSize), cancellation)
                    .ConfigureAwait(false));
            }

            if (sample.Count == 0)
            {
                return null;
            }

            await using var probe = conn.CreateCommand();
            probe.CommandText = _rebuild.ProbeSql;
            probe.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint,
                Value = sample.Select(x => x.Sequence).ToArray()
            });

            var bySequence = sample.ToDictionary(x => x.Sequence);
            var scratch = new NpgsqlParameter();

            await using var reader = await probe.ExecuteReaderAsync(cancellation).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellation).ConfigureAwait(false))
            {
                var sequence = reader.GetInt64(0);
                if (!bySequence.TryGetValue(sequence, out var e)) continue;

                for (var i = 0; i < _rebuild.ReadValues.Count; i++)
                {
                    var read = _rebuild.ReadValues[i];
                    if (read.EventType != e.EventType) continue;

                    scratch.Value = null;
                    read.Setter.SetValue(scratch, e);

                    var expected = scratch.Value is DBNull ? null : scratch.Value;
                    var actual = await reader.IsDBNullAsync(i + 1, cancellation).ConfigureAwait(false)
                        ? null
                        : reader.GetValue(i + 1);

                    if (!Equals(FlatTableJson.AsStored(expected), FlatTableJson.AsStored(actual)))
                    {
                        return
                            $"{read.Description} of the event with sequence {sequence} reads as {actual ?? "null"} in SQL, where the projection writes {expected ?? "null"}";
                    }
                }
            }

            return null;
        }
        catch (PostgresException e)
        {
            return $"PostgreSQL refused to read the events in SQL: {e.MessageText}";
        }
    }
}
