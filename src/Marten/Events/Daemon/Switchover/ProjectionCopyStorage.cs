#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using Marten.Events.Projections;
using Marten.Events.Schema;
using Marten.Services;
using Marten.Storage;
using Npgsql;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     marten#6519: the copies of one database, as JasperFx asks for them (jasperfx#1572). JasperFx decides when something
///     happens and writes the records. This keeps them, creates and drops the tables, and does the switch.
/// </summary>
internal sealed class ProjectionCopyStorage: IProjectionCopyStorage
{
    private static readonly TimeSpan TimeToFollow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TimeToFollowBeforeRemoving = TimeSpan.FromSeconds(10);

    private readonly DocumentStore _store;
    private readonly MartenDatabase _database;
    private readonly SwitchoverSettings _options;
    private readonly System.Threading.Lock _lock = new();
    private ImHashMap<string, CopyTables> _copyTables = ImHashMap<string, CopyTables>.Empty;

    public ProjectionCopyStorage(DocumentStore store, MartenDatabase database)
    {
        _store = store;
        _database = database;
        _options = store.Options.Projections.Switchover;
    }

    /// <summary>For the tests, see <see cref="TableSwitch.BeforeCommit" />.</summary>
    internal Func<NpgsqlConnection, NpgsqlTransaction, Task>? BeforeCommit { get; set; }

    private string eventSchema => _store.Options.EventGraph.DatabaseSchemaName;
    private string copies => Sql.Name(eventSchema, ProjectionCopiesTable.Name);
    private string shards => Sql.Name(eventSchema, ProjectionCopyShardsTable.Name);
    private string generations => Sql.Name(eventSchema, ProjectionGenerationsTable.Name);
    private string progression => Sql.Name(eventSchema, EventProgressionTable.Name);

    // A plan that an earlier copy left behind would have a new one skip the identities that were done then
    private string forgetPlansOf(IReadOnlyList<SwitchoverMember> members)
        => $"delete from {Sql.Name(eventSchema, RebuildQueueTable.Name)} where {ProgressionRows.PlansOf(members)}; " +
           $"delete from {Sql.Name(eventSchema, RebuildPlanTable.Name)} where {ProgressionRows.PlansOf(members)}";

    /// <summary>Where the tables are that are not live. What is built is there, and after a switch what went out.</summary>
    internal static TablePlace PlaceOf(ProjectionCopyRecord record)
        => (record.State is ProjectionCopyState.Building or ProjectionCopyState.Switching) == (record.Direction == ProjectionCopyDirection.Forward)
            ? TablePlace.Shadow
            : TablePlace.Retired;

    private static TablePlace otherThan(TablePlace place) => place == TablePlace.Shadow ? TablePlace.Retired : TablePlace.Shadow;

    private static ProjectionCopyProblem toProblem(SwitchProblem x)
        => new(x.Code, x.Message) { Shard = x.Shard, Tenant = x.Tenant, Member = x.Member, Count = x.Count, NeedsPerson = x.NeedsPerson };

    private static ProjectionCopyProblem[] toProblems(IEnumerable<SwitchProblem> problems) => problems.Select(toProblem).ToArray();

    private static ProjectionCopyCheck toCheck(SwitchFindings findings) => new(toProblems(findings.Problems), toProblems(findings.Notices));

    // With an empty search path PostgreSQL describes every table in full, and nothing is found by accident
    private async Task<T> withCatalogAsync<T>(Func<NpgsqlConnection, TableCatalog, Task<T>> action, CancellationToken token)
    {
        await _database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var connection = _database.CreateConnection();
        await connection.OpenAsync(token).ConfigureAwait(false);
        var catalog = new TableCatalog(connection, null, token);
        try
        {
            await catalog.ExecuteAsync("set search_path = ''").ConfigureAwait(false);
            return await action(connection, catalog).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable && e.MessageText.Contains(".mt_projection_"))
        {
            throw new InvalidOperationException(
                $"The tables that opts.Projections.EnableSwitchover needs are not in the schema {eventSchema} of database {_database.Identifier} yet. Apply the schema changes of this version first.", e);
        }
        finally
        {
            // The next one to get it from the pool may have turned off Npgsql's own reset
            if (connection.FullState == ConnectionState.Open)
            {
                await new TableCatalog(connection, null, CancellationToken.None).ExecuteAsync("reset search_path").ConfigureAwait(false);
            }
        }
    }

    private sealed record Stored(ProjectionCopyRecord Record, IReadOnlyList<SwitchoverTable> Tables, bool Following);

    private Task<List<Stored>> readAllAsync(TableCatalog catalog, string condition = "", params object[] parameters) => catalog.QueryAsync(
        $"select data::text, revision, tables::text, following from {copies} {condition} order by projection_name, version",
        r => new Stored(ProjectionCopyRecord.FromJson(r.GetString(0)) with { Revision = r.GetInt64(1) }, SwitchoverGroup.TablesFromJson(r.GetString(2)), r.GetBoolean(3)),
        parameters);

    private async Task<Stored?> readAsync(TableCatalog catalog, string projectionName, uint version)
        => (await readAllAsync(catalog, "where projection_name = $1 and version = $2", projectionName, (int)version).ConfigureAwait(false)).FirstOrDefault();

    public Task<ProjectionCopySnapshot> FetchAsync(CancellationToken token) => withCatalogAsync(async (connection, catalog) =>
    {
        var stored = await readAllAsync(catalog).ConfigureAwait(false);
        var reports = stored.Count == 0
            ? []
            : await catalog.QueryAsync($"select data::text, reported_at from {shards} order by projection_name, version, shard",
                r => ProjectionCopyShard.FromJson(r.GetString(0)) with { ReportedAt = r.GetFieldValue<DateTimeOffset>(1) }).ConfigureAwait(false);

        // Read last, so that no report is from later than this
        var now = await catalog.QueryAsync("select pg_catalog.clock_timestamp()", r => r.GetFieldValue<DateTimeOffset>(0)).ConfigureAwait(false);

        // The process that switched may have died before every partition had followed, or somebody was in its way
        foreach (var left in stored.Where(x => x.Following))
        {
            try
            {
                await followAsync(connection, left.Record.ProjectionName, left.Record.Version, left.Tables, TimeToFollow, new SwitchFindings(), token).ConfigureAwait(false);
            }
            catch (PostgresException)
            {
                // The snapshot is still right, and the next one tries again
            }
        }

        return new ProjectionCopySnapshot(now[0], stored.Select(x => x.Record).ToArray(), reports)
        {
            IsProtected = await catalog.ScalarAsync<bool>(
                $"select exists (select 1 from {generations} where generation > 0 and guarded) and exists (select 1 from pg_catalog.pg_trigger t " +
                $"where t.tgrelid = {Sql.Literal(progression)}::pg_catalog.regclass and t.tgname = '{ProgressionGuard.TriggerName}' and t.tgenabled in ('O', 'A'))").ConfigureAwait(false)
        };
    }, token);

    /// <summary>
    ///     Lets nodes that know nothing of a switch write again, for somebody who goes back to a Marten before 10.8 or turns the
    ///     switchover off. Not while there is a copy or an old table, which such a node would leave behind. A copy that is begun
    ///     right afterwards does no harm: the switch protects its projection again.
    /// </summary>
    public Task<ProjectionCopyCheck> RemoveProtectionAsync(CancellationToken token) => withCatalogAsync(async (connection, _) =>
    {
        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        var catalog = new TableCatalog(connection, transaction, token);
        try
        {
            // Nobody begins a copy between the look and the change
            await catalog.ExecuteAsync($"set local lock_timeout = '5s'; lock table {copies} in share row exclusive mode").ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return new ProjectionCopyCheck([new ProjectionCopyProblem("lock-timeout", "A switchover is being started or changed at this moment. Try again.")], []);
        }

        var stored = await readAllAsync(catalog).ConfigureAwait(false);
        if (stored.Count > 0)
        {
            return new ProjectionCopyCheck(stored.Select(x => new ProjectionCopyProblem(ProjectionCopyCodes.CopyExists,
                $"There is a switchover of projection {x.Record.ProjectionName} ({x.Record.State}). Give it up with --abandon, or drop its old tables with --drop-old.")
            {
                Projection = x.Record.ProjectionName
            }).ToArray(), []);
        }

        await catalog.ExecuteAsync($"update {generations} set guarded = false where guarded").ConfigureAwait(false);
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return new ProjectionCopyCheck([], []);
    }, token);

    /// <returns>How many partitions are left.</returns>
    private Task<int> followAsync(NpgsqlConnection connection, string projectionName, uint version,
        IReadOnlyList<SwitchoverTable> tables, TimeSpan timeLimit, SwitchFindings findings, CancellationToken token)
        => TenantChange.FollowAsync(connection, eventSchema, new TenantChange.CopiedTables(projectionName, (int)version, tables, true), _options, timeLimit, findings, token);

    public Task<ProjectionCopyCheck> CheckAsync(string projectionName, uint version, CancellationToken token) => withCatalogAsync(async (connection, catalog) =>
    {
        var findings = new SwitchFindings();
        var source = CopySource.Find(_store, projectionName, version, findings);
        if (source == null || !findings.Ok) return toCheck(findings);

        var stored = await readAsync(catalog, projectionName, version).ConfigureAwait(false);
        if (stored == null)
        {
            var group = source.Group.Tables;
            await new SwitchChecks(group, _options, eventSchema).LiveTablesAsync(connection, null, TablePlace.Retired, findings, token).ConfigureAwait(false);
            var there = await catalog.MembersAsync(group, TablePlace.Shadow).ConfigureAwait(false);
            if (there.Count > 0)
            {
                findings.Refuse("shadow-schema-in-use",
                    $"There are tables where the copy would go: {SwitchFindings.List(there.Select(x => x.QualifiedName))}. No record says what they are, so they are left alone. Drop them first.");
            }

            return toCheck(findings);
        }

        compareTables(source.Group, stored.Tables, findings);
        var place = PlaceOf(stored.Record);
        var checks = new SwitchChecks(stored.Tables, _options, eventSchema);
        await checks.LiveTablesAsync(connection, null, otherThan(place), findings, token).ConfigureAwait(false);
        await checks.CopyAsync(connection, null, place, findings, token).ConfigureAwait(false);

        // Somebody always has a transaction open. One that a switch would wait for in vain has been open for that long already
        await TableSwitch.OlderSnapshotsAsync(connection, TimeSpan.Zero, findings, token, _options.OlderTransactionTimeout).ConfigureAwait(false);
        return toCheck(findings);
    }, token);

    private static void compareTables(SwitchoverGroup group, IReadOnlyList<SwitchoverTable> recorded, SwitchFindings findings)
    {
        if (group.DescribeDifference(recorded) is { } difference)
        {
            findings.Refuse("tables-differ",
                $"The tables of projection {group} are not the ones the copy was made with. {difference} Give up this switchover (projections switchover {group.ProjectionName} --abandon) and start it again.");
        }
    }

    public async Task<ProjectionCopyCheck> CreateAsync(ProjectionCopyRecord record, CancellationToken token)
    {
        var check = await CheckAsync(record.ProjectionName, record.Version, token).ConfigureAwait(false);
        var findings = new SwitchFindings();
        var source = CopySource.Find(_store, record.ProjectionName, record.Version, findings);
        if (source == null || !findings.Ok) return check;

        // With the application's search path: Marten's DDL can name the operator class of an extension without its schema
        await using var connection = _database.CreateConnection();
        await connection.OpenAsync(token).ConfigureAwait(false);
        var builder = new CopyTableBuilder(_store.Options, source.Group.Tables);

        await using (var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false))
        {
            var catalog = new TableCatalog(connection, transaction, token);
            var inserted = await catalog.ExecuteAsync(
                $"insert into {copies} (projection_name, version, revision, data, tables) values ($1, $2, $3, $4::text::jsonb, $5::text::jsonb) on conflict do nothing",
                record.ProjectionName, (int)record.Version, record.Revision, record.ToJson(), source.Group.TablesToJson()).ConfigureAwait(false);
            if (inserted == 0)
            {
                return new ProjectionCopyCheck([new ProjectionCopyProblem(ProjectionCopyCodes.CopyExists, $"There is a switchover of projection {source.Group} already.")], []);
            }

            if (!check.Ok) return check;

            var copyMembers = source.Group.Members.Select(x => x.ForCopy()).ToArray();
            try
            {
                // Adding a foreign key to the copy locks the live table it refers to
                await catalog.ExecuteAsync(
                    $"set local lock_timeout = '5s'; delete from {progression} where {ProgressionRows.Of(copyMembers)}; {forgetPlansOf(copyMembers)}; " +
                    $"delete from {shards} where projection_name = {Sql.Literal(record.ProjectionName)} and version = {(int)record.Version}").ConfigureAwait(false);
                await catalog.ExecuteAsync(builder.CreationScript(copyTablesOf(source, TablePlace.Shadow).Mappings)).ConfigureAwait(false);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                return new ProjectionCopyCheck([new ProjectionCopyProblem("schema-not-usable", $"The user of this connection may not create the tables of the copy: {e.MessageText}.")], check.Notices);
            }

            // What differs now would still differ at the switch, days later
            await catalog.ExecuteAsync("set local search_path = ''").ConfigureAwait(false);
            await new SwitchChecks(source.Group.Tables, _options, eventSchema).CopyAsync(connection, transaction, TablePlace.Shadow, findings, token).ConfigureAwait(false);
            var differs = findings.Problems.Where(x => x.Code != "partitions-differ").ToArray();
            if (differs.Length > 0) return new ProjectionCopyCheck(toProblems(differs), check.Notices);

            await transaction.CommitAsync(token).ConfigureAwait(false);
        }

        // One transaction for all partitions would need thousands of locks
        var notices = check.Notices.Concat(toProblems(findings.Notices)).Distinct().ToList();
        try
        {
            await builder.AddMissingPartitionsAsync(connection, TablePlace.Shadow, token).ConfigureAwait(false);
        }
        catch (NpgsqlException e)
        {
            // The copy exists. Its first batch does this again
            notices.Add(new ProjectionCopyProblem("partitions-to-create", $"The copy was created, but not all of its partitions yet: {e.Message}"));
        }

        return new ProjectionCopyCheck([], notices);
    }

    public Task<bool> TryUpdateAsync(ProjectionCopyRecord record, CancellationToken token) => withCatalogAsync(async (connection, _) =>
    {
        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        var catalog = new TableCatalog(connection, transaction, token);
        try
        {
            await catalog.ExecuteAsync("set local lock_timeout = '2s'").ConfigureAwait(false);
            var updated = await catalog.ExecuteAsync(
                $"update {copies} set revision = revision + 1, data = $1::text::jsonb where projection_name = $2 and version = $3 and revision = $4",
                (record with { Revision = record.Revision + 1 }).ToJson(), record.ProjectionName, (int)record.Version, record.Revision).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return updated == 1;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            // A switch holds the record until it is done
            return false;
        }
    }, token);

    public Task ReportShardAsync(ProjectionCopyShard shard, CancellationToken token) => withCatalogAsync((_, catalog) => catalog.ExecuteAsync(
        $"insert into {shards} (projection_name, version, shard, reported_at, data) select $1, $2, $3, pg_catalog.clock_timestamp(), $4::text::jsonb " +
        $"where exists (select 1 from {copies} where projection_name = $1 and version = $2) " +
        "on conflict (projection_name, version, shard) do update set reported_at = excluded.reported_at, data = excluded.data",
        shard.ProjectionName, (int)shard.Version, shard.ShardIdentity, shard.ToJson()), token);

    public Task<long> ReadGenerationAsync(ShardName shard, CancellationToken token)
    {
        if (shard.IsCopy) return Task.FromResult(0L);

        // The agent of a composite carries one number for its members. One that joined since the last switch has none yet
        var members = new List<SwitchoverMember> { new(shard.Name, shard.Version) };
        if (_store.Options.Projections.All.FirstOrDefault(x => x.Name == shard.Name && Math.Max(1, x.Version) == Math.Max(1, shard.Version)) is CompositeProjection composite)
        {
            members.AddRange(composite.AllProjections().Select(x => new SwitchoverMember(x.Name, x.Version)));
        }

        return withCatalogAsync((_, catalog) => catalog.ScalarAsync<long>(
            $"select coalesce(max(generation), 0) from {generations} where {ProgressionRows.GenerationsOf(members)}"), token);
    }

    public Task<ProjectionSwitchResult> SwitchAsync(ProjectionSwitchRequest request, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        return withCatalogAsync(async (connection, catalog) =>
        {
            var record = request.Record;
            var findings = new SwitchFindings();
            ProjectionSwitchResult result(ProjectionSwitchOutcome outcome) => new(outcome, toProblems(findings.Problems), toProblems(findings.Notices));

            var source = CopySource.Find(_store, record.ProjectionName, record.Version, findings);
            if (source == null || !findings.Ok) return result(ProjectionSwitchOutcome.Refused);

            var stored = await readAsync(catalog, record.ProjectionName, record.Version).ConfigureAwait(false);
            if (stored == null || stored.Record.Revision != record.Revision) return result(ProjectionSwitchOutcome.NotSwitching);
            compareTables(source.Group, stored.Tables, findings);
            if (!findings.Ok) return result(ProjectionSwitchOutcome.Refused);

            // A tenant that was added since the last batch of the copy
            var place = PlaceOf(record);
            await new CopyTableBuilder(_store.Options, stored.Tables).AddMissingPartitionsAsync(connection, place, token).ConfigureAwait(false);
            var tenants = await registeredTenantsAsync(token).ConfigureAwait(false);

            var (outcome, keys) = await new TableSwitch(_options, eventSchema) { BeforeCommit = BeforeCommit }.ExecuteAsync(connection,
                new TableSwitchRequest(source.Group, place, record.Revision,
                    found => (request.CompletedWith(toProblems(found.Notices)) with { Revision = record.Revision + 1 }).ToJson(),
                    request.Expected.Select(x => new LivePosition(x.Name.Identity, x.Sequence)).ToArray(), tenants, request.TimeLimit - clock.Elapsed),
                findings, token).ConfigureAwait(false);

            if (outcome != SwitchOutcome.Switched)
            {
                return result(outcome switch
                {
                    SwitchOutcome.Busy => ProjectionSwitchOutcome.Busy,
                    SwitchOutcome.NotSwitching => ProjectionSwitchOutcome.NotSwitching,
                    _ => ProjectionSwitchOutcome.Refused
                });
            }

            try
            {
                await TableSwitch.ValidateAsync(connection, keys, findings, token).ConfigureAwait(false);
                var timeLeft = request.TimeLimit - clock.Elapsed;
                await followAsync(connection, record.ProjectionName, record.Version, stored.Tables, timeLeft > TimeToFollow ? timeLeft : TimeToFollow, findings, token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is NpgsqlException or OperationCanceledException)
            {
                // It is committed, so nothing may say otherwise. FetchAsync() goes on with the partitions
                findings.Notice("after-switch", $"The switch is done. What comes after it was interrupted and is finished later: {e.Message}");
            }

            return result(ProjectionSwitchOutcome.Switched);
        }, token);
    }

    // Null when the store has no list of tenants, and then every row counts
    private async Task<IReadOnlySet<string>?> registeredTenantsAsync(CancellationToken token)
    {
        if (!_store.Options.EventGraph.UseTenantPartitionedEvents) return null;

        try
        {
            var tenants = await _database.FetchManagedTenantIdsAsync(token).ConfigureAwait(false);
            return tenants.Count == 0 ? null : tenants.ToHashSet(StringComparer.Ordinal);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return null;
        }
    }

    public Task RemoveAsync(ProjectionCopyRecord record, CancellationToken token) => withCatalogAsync(async (connection, catalog) =>
    {
        var stored = await readAsync(catalog, record.ProjectionName, record.Version).ConfigureAwait(false);
        if (stored == null) return false;

        // Until they have followed, the partitions of the live table are in the schema of the one that goes
        var findings = new SwitchFindings();
        var left = await followAsync(connection, record.ProjectionName, record.Version, stored.Tables, TimeToFollowBeforeRemoving, findings, token).ConfigureAwait(false);
        if (left > 0)
        {
            throw new InvalidOperationException(
                $"The tables of projection {record.ProjectionName} that are no longer used can't be dropped yet, and this is tried again. {string.Join(" ", findings.Notices.Select(x => x.Message))}");
        }

        // One of the two is empty, whichever way the last switch went
        var builder = new CopyTableBuilder(_store.Options, stored.Tables);
        await builder.DropAsync(connection, TablePlace.Shadow, _options, token).ConfigureAwait(false);
        await builder.DropAsync(connection, TablePlace.Retired, _options, token).ConfigureAwait(false);

        var members = record.Members.Select(x => new SwitchoverMember(x.Name, x.Version))
            .Prepend(new SwitchoverMember(record.ProjectionName, record.Version)).Select(x => x.ForCopy()).ToArray();
        await catalog.ExecuteAsync($"delete from {progression} where {ProgressionRows.Of(members)}; {forgetPlansOf(members)}").ConfigureAwait(false);

        // Another version of the projection can have a copy as well, and dead letters don't say which version they are from
        if ((await readAllAsync(catalog, "where projection_name = $1", record.ProjectionName).ConfigureAwait(false)).Count == 1)
        {
            var options = SessionOptions.ForDatabase(_database);
            options.AllowAnyTenant = true;
            await using var session = _store.LightweightSession(options);
            foreach (var name in members.Select(x => x.Name).Distinct()) session.DeleteWhere<DeadLetterEvent>(x => x.ProjectionName == name);
            await session.SaveChangesAsync(token).ConfigureAwait(false);
        }

        // The record comes last. As long as it is there, all of this is done again
        await catalog.ExecuteAsync(
            $"with gone as (delete from {copies} where projection_name = $1 and version = $2 returning 1) " +
            $"delete from {shards} where projection_name = $1 and version = $2 and exists (select 1 from gone)",
            record.ProjectionName, (int)record.Version).ConfigureAwait(false);
        return true;
    }, token);

    public Task<ProjectionCopyCheck> CompareDocumentsAsync(ProjectionCopyRecord record, CancellationToken token) => withCatalogAsync(async (_, catalog) =>
    {
        var findings = new SwitchFindings();
        var source = CopySource.Find(_store, record.ProjectionName, record.Version, findings);
        if (source == null || !findings.Ok) return toCheck(findings);

        await new DocumentComparison(catalog, progression, source.Group, PlaceOf(record)).RunAsync(findings, token).ConfigureAwait(false);
        return toCheck(findings);
    }, token);

    /// <summary>The store for the agents of a copy, whose sessions use the tables that are not live.</summary>
    public DocumentStore StoreFor(ProjectionCopyRecord record)
    {
        var findings = new SwitchFindings();
        var source = CopySource.Find(_store, record.ProjectionName, record.Version, findings);
        if (source == null || !findings.Ok)
        {
            throw new InvalidOperationException(
                $"There can't be a switchover of projection {record.ProjectionName}. {string.Join(" ", findings.Problems.Select(x => x.Message))}");
        }

        var place = PlaceOf(record);
        var builder = new CopyTableBuilder(_store.Options, source.Group.Tables);
        return _store.UsingCopyTables(copyTablesOf(source, place),
            token => withCatalogAsync((connection, _) => builder.AddMissingPartitionsAsync(connection, place, token), token));
    }

    // Every shard and every tenant asks for a store. They share the mappings and the storage that is built from them
    private CopyTables copyTablesOf(CopySource source, TablePlace place)
    {
        var key = $"{source.Group.ProjectionName}:{source.Group.Version}:{place}";
        lock (_lock)
        {
            if (_copyTables.TryFind(key, out var tables)) return tables;

            tables = new CopyTables(source.Mappings, place, _database.Providers);
            _copyTables = _copyTables.AddOrUpdate(key, tables);
            return tables;
        }
    }
}
