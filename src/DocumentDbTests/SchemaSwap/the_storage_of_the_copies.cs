using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Switchovers;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Daemon.Switchover;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

public record SwapDriven(string Driver, int Miles);

public class SwapTrip
{
    public Guid Id { get; set; }
    public int Miles { get; set; }
}

public class SwapDriver
{
    public string Id { get; set; }
    public int Trips { get; set; }
}

public partial class SwapTripProjection: SingleStreamProjection<SwapTrip, Guid>
{
    public SwapTripProjection() => Name = "SwapTrip";
    public void Apply(SwapDriven e, SwapTrip trip) => trip.Miles += e.Miles;
}

public partial class SwapDriverProjection: MultiStreamProjection<SwapDriver, string>
{
    public SwapDriverProjection()
    {
        Name = "SwapDriver";
        Identity<SwapDriven>(x => x.Driver);
    }

    public void Apply(SwapDriven e, SwapDriver driver) => driver.Trips++;
}

public partial class ProjectionWithAStore: SingleStreamProjection<SwapTrip, Guid>
{
    private readonly IDocumentStore _store;

    public ProjectionWithAStore(IDocumentStore store)
    {
        _store = store;
        Name = "SwapTrip";
    }

    public void Apply(SwapDriven e, SwapTrip trip) => trip.Miles += _store == null ? 0 : 1;
}

/// <summary>marten#6519: a second projection that writes the documents of another one.</summary>
public partial class OtherSwapTripProjection: SingleStreamProjection<SwapTrip, Guid>
{
    public OtherSwapTripProjection() => Name = "OtherSwapTrip";
    public void Apply(SwapDriven e, SwapTrip trip) => trip.Miles += e.Miles;
}

public partial class SwapEventProjection: EventProjection
{
    public SwapEventProjection() => Name = "SwapEvents";
    public void Project(SwapDriven e, IDocumentOperations ops) => ops.Store(new SwapDriver { Id = e.Driver });
}

/// <summary>
///     marten#6519: what JasperFx's agents and commands ask of Marten, one call after the other. No agent runs here. The
///     documents of the copy are stored through the store that its agents get, and the progress rows are written by hand.
/// </summary>
public class the_storage_of_the_copies: SchemaSwapContext
{
    private const string Name = "SwapTrips";
    private readonly Guid _id = Guid.NewGuid();

    private DocumentStore buildStore(Action<StoreOptions> configure = null, bool projections = true) => SeparateStore(opts =>
    {
        opts.Projections.EnableSwitchover = true;
        opts.Projections.Switchover.OlderTransactionTimeout = 200.Milliseconds();
        opts.Projections.Switchover.LockTimeout = 100.Milliseconds();
        opts.Projections.Switchover.LockAttempts = 3;
        if (projections)
        {
            opts.Projections.CompositeProjectionFor(Name, x =>
            {
                x.Add<SwapTripProjection>();
                x.Add<SwapDriverProjection>(2);
            });
        }

        configure?.Invoke(opts);
    });

    private static ProjectionCopyStorage storageOf(DocumentStore store) => store.CopyStorageFor((IEventDatabase)store.Storage.Database);

    private static ProjectionCopyRecord newRecord(string name = Name, params string[] members) => new()
    {
        ProjectionName = name,
        Version = versionOf(name),
        CopyId = Guid.NewGuid(),
        State = ProjectionCopyState.Building,
        Members = (members.Length == 0 && name == Name ? ["SwapTrip", "SwapDriver"] : members).Select(x => new ProjectionCopyMember(x, 1)).ToArray()
    };

    // A composite has version 0 as long as nobody gives it another
    private static uint versionOf(string name) => name == Name ? 0u : 1u;

    private static string codes(IEnumerable<ProjectionCopyProblem> problems) => problems.Select(x => x.Code).Distinct().Order().Join(",");

    private async Task<(DocumentStore Store, ProjectionCopyStorage Storage)> buildAsync(Action<StoreOptions> configure = null)
    {
        var store = buildStore(configure);
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await storeAsync(store, 1);
        await progressAsync("", 10);
        return (store, storageOf(store));
    }

    private async Task storeAsync(DocumentStore store, int miles, params string[] moreDrivers)
    {
        await using var session = store.LightweightSession();
        session.Store(new SwapTrip { Id = _id, Miles = miles });
        foreach (var driver in moreDrivers.Append("Ann")) session.Store(new SwapDriver { Id = driver, Trips = miles });
        await session.SaveChangesAsync();
    }

    private async Task progressAsync(string suffix, long position)
    {
        foreach (var name in new[] { Name, "SwapTrip", "SwapDriver" })
        {
            await ExecuteAsync($"insert into {Live}.mt_event_progression (name, last_seq_id) values ('{name}{suffix}:All', {position}) on conflict (name) do update set last_seq_id = excluded.last_seq_id");
        }
    }

    private async Task<ProjectionCopyRecord> findAsync(ProjectionCopyStorage storage) => (await storage.FetchAsync(default)).Find(Name, 0);

    // From a copy that caught up to one that is live, or the way back
    private async Task<ProjectionSwitchResult> switchAsync(ProjectionCopyStorage storage, long position = 10)
    {
        var record = await findAsync(storage);
        (await storage.TryUpdateAsync(record with { State = ProjectionCopyState.Switching, SwitchId = Guid.NewGuid() }, default)).ShouldBeTrue();
        record = await findAsync(storage);
        return await storage.SwitchAsync(new ProjectionSwitchRequest(record, record with { State = ProjectionCopyState.Switched },
            [new ProjectionPosition(ShardName.Compose(Name, version: 0), position)], 20.Seconds()), default);
    }

    private async Task<int> milesAsync(DocumentStore store)
    {
        await using var session = store.QuerySession();
        return (await session.LoadAsync<SwapTrip>(_id))?.Miles ?? 0;
    }

    [Fact]
    public async Task from_the_first_table_to_the_last()
    {
        var (store, storage) = await buildAsync();
        (await storage.CheckAsync(Name, 0, default)).Problems.ShouldBeEmpty();
        (await storage.FetchAsync(default)).Records.ShouldBeEmpty();

        var created = await storage.CreateAsync(newRecord(), default);
        created.Problems.ShouldBeEmpty();
        var record = await findAsync(storage);
        record.State.ShouldBe(ProjectionCopyState.Building);
        record.Members.Select(x => x.Name).ShouldBe(["SwapTrip", "SwapDriver"]);

        // Marten sees nothing to change while the copy is there
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        var copy = storage.StoreFor(record);
        (await milesAsync(copy)).ShouldBe(0);
        await storeAsync(copy, 2);
        await progressAsync("~copy", 10);
        (await milesAsync(store)).ShouldBe(1);
        (await storage.CheckAsync(Name, 0, default)).Problems.ShouldBeEmpty();

        var shard = ShardName.Compose(Name, version: 0);
        (await storage.ReadGenerationAsync(shard, default)).ShouldBe(0);
        var result = await switchAsync(storage);
        result.Problems.ShouldBeEmpty();
        result.Outcome.ShouldBe(ProjectionSwitchOutcome.Switched);
        (await milesAsync(store)).ShouldBe(2);
        (await storage.ReadGenerationAsync(shard, default)).ShouldBe(1);
        (await storage.ReadGenerationAsync(shard.ForCopy(), default)).ShouldBe(0);
        record = await findAsync(storage);
        record.State.ShouldBe(ProjectionCopyState.Switched);
        (await store.Storage.Database.AllProjectionProgress()).ShouldNotBeEmpty();

        // The way back: the retired tables follow, and are switched in again
        (await storage.TryUpdateAsync(record with { State = ProjectionCopyState.Building, Direction = ProjectionCopyDirection.Back }, default)).ShouldBeTrue();
        var back = storage.StoreFor(await findAsync(storage));
        (await milesAsync(back)).ShouldBe(1);
        await storeAsync(back, 3);
        (await switchAsync(storage)).Outcome.ShouldBe(ProjectionSwitchOutcome.Switched);
        (await milesAsync(store)).ShouldBe(3);
        (await storage.ReadGenerationAsync(shard, default)).ShouldBe(2);

        record = await findAsync(storage);
        (await storage.TryUpdateAsync(record with { State = ProjectionCopyState.Removing }, default)).ShouldBeTrue();
        await storage.RemoveAsync(await findAsync(storage), default);
        (await storage.FetchAsync(default)).Records.ShouldBeEmpty();
        (await ScalarAsync<long>($"select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname in ('{Shadow}', '{Retired}')")).ShouldBe(0);
        (await ScalarAsync<long>($"select count(*) from {Live}.mt_event_progression where name like '%~copy%'")).ShouldBe(0);
        (await milesAsync(store)).ShouldBe(3);
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        // Again from the beginning, and the number goes on
        (await storage.CreateAsync(newRecord(), default)).Problems.ShouldBeEmpty();
        (await storage.ReadGenerationAsync(shard, default)).ShouldBe(2);
    }

    // From no copy to no copy, with a switch between them
    private async Task switchAndDropAsync(ProjectionCopyStorage storage)
    {
        (await storage.CreateAsync(newRecord(), default)).Problems.ShouldBeEmpty();
        await storeAsync(storage.StoreFor(await findAsync(storage)), 2);
        await progressAsync("~copy", 10);
        (await switchAsync(storage)).Problems.ShouldBeEmpty();
        (await storage.TryUpdateAsync((await findAsync(storage)) with { State = ProjectionCopyState.Removing }, default)).ShouldBeTrue();
        await storage.RemoveAsync(await findAsync(storage), default);
    }

    // As a node that knows nothing of the switch, and back again
    private async Task<bool> canAnOlderNodeWriteAsync()
    {
        try
        {
            await ExecuteAsync($"begin; update {Live}.mt_event_progression set last_seq_id = last_seq_id + 1 where name = '{Name}:All'; rollback");
            return true;
        }
        catch (PostgresException e) when (e.SqlState == ProgressionGuard.SqlState)
        {
            return false;
        }
    }

    private static async Task<bool> isProtectedAsync(ProjectionCopyStorage storage) => (await storage.FetchAsync(default)).IsProtected!.Value;

    [Fact]
    public async Task an_older_marten_after_a_switch_needs_the_protection_removed()
    {
        var (store, storage) = await buildAsync();
        (await isProtectedAsync(storage)).ShouldBeFalse();
        (await storage.CreateAsync(newRecord(), default)).Problems.ShouldBeEmpty();
        await progressAsync("~copy", 10);

        // Not while a copy is built, and not while there are old tables
        await shouldBeRefusedAsync();
        (await switchAsync(storage)).Problems.ShouldBeEmpty();
        (await isProtectedAsync(storage)).ShouldBeTrue();
        await shouldBeRefusedAsync();
        (await isProtectedAsync(storage)).ShouldBeTrue();
        (await canAnOlderNodeWriteAsync()).ShouldBeFalse();

        (await storage.TryUpdateAsync((await findAsync(storage)) with { State = ProjectionCopyState.Removing }, default)).ShouldBeTrue();
        await storage.RemoveAsync(await findAsync(storage), default);
        (await isProtectedAsync(storage)).ShouldBeTrue();

        // Again is as good as once
        for (var i = 0; i < 2; i++)
        {
            (await storage.RemoveProtectionAsync(default)).Problems.ShouldBeEmpty();
            (await isProtectedAsync(storage)).ShouldBeFalse();
            (await canAnOlderNodeWriteAsync()).ShouldBeTrue();
        }

        // Nothing for a node of this version to repair, which would put the protection back before the older one is there
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await isProtectedAsync(storage)).ShouldBeFalse();
        (await storage.ReadGenerationAsync(ShardName.Compose(Name, version: 0), default)).ShouldBe(1);

        // The next switch protects, and not the copy before it
        (await storage.CreateAsync(newRecord(), default)).Problems.ShouldBeEmpty();
        (await canAnOlderNodeWriteAsync()).ShouldBeTrue();
        await progressAsync("~copy", 10);
        (await switchAsync(storage)).Problems.ShouldBeEmpty();
        (await isProtectedAsync(storage)).ShouldBeTrue();
        (await canAnOlderNodeWriteAsync()).ShouldBeFalse();
        (await storage.ReadGenerationAsync(ShardName.Compose(Name, version: 0), default)).ShouldBe(2);

        async Task shouldBeRefusedAsync()
        {
            var problem = (await storage.RemoveProtectionAsync(default)).Problems.Single();
            problem.Code.ShouldBe(ProjectionCopyCodes.CopyExists);
            problem.Projection.ShouldBe(Name);
        }
    }

    [Fact]
    public async Task removing_the_protection_waits_for_a_copy_that_is_being_started()
    {
        var (_, storage) = await buildAsync();
        await switchAndDropAsync(storage);

        // CreateAsync() has put its record there and not committed yet
        await using var conn = await OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await ExecuteAsync(conn, $"insert into {Live}.mt_projection_copies (projection_name, version, revision, data, tables) values ('{Name}', 0, 1, '{newRecord().ToJson().Replace("'", "''")}', '[]')", transaction);
        var removing = storage.RemoveProtectionAsync(default);
        await Task.Delay(300.Milliseconds());
        removing.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync();

        codes((await removing).Problems).ShouldBe("copy-exists");
        (await isProtectedAsync(storage)).ShouldBeTrue();
    }

    [Fact]
    public async Task a_copy_that_is_started_while_the_protection_is_removed_is_protected_by_its_switch()
    {
        var (_, storage) = await buildAsync();
        await switchAndDropAsync(storage);

        // RemoveProtectionAsync() has looked and not committed yet
        await using var conn = await OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await ExecuteAsync(conn, $"lock table {Live}.mt_projection_copies in share row exclusive mode; update {Live}.mt_projection_generations set guarded = false", transaction);
        var starting = storage.CreateAsync(newRecord(), default);
        await Task.Delay(300.Milliseconds());
        starting.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync();

        (await starting).Problems.ShouldBeEmpty();
        (await isProtectedAsync(storage)).ShouldBeFalse();
        await progressAsync("~copy", 10);
        (await switchAsync(storage)).Problems.ShouldBeEmpty();
        (await isProtectedAsync(storage)).ShouldBeTrue();
        (await canAnOlderNodeWriteAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task removing_the_protection_and_starting_a_copy_at_the_same_moment()
    {
        var (_, storage) = await buildAsync();
        for (var i = 0; i < 6; i++)
        {
            await switchAndDropAsync(storage);
            var removing = Task.Run(() => storage.RemoveProtectionAsync(default));
            var starting = Task.Run(() => storage.CreateAsync(newRecord(), default));

            (await starting).Problems.ShouldBeEmpty();
            var removed = await removing;
            codes(removed.Problems).ShouldBe(removed.Ok ? "" : "copy-exists");
            (await isProtectedAsync(storage)).ShouldBe(!removed.Ok);

            (await storage.TryUpdateAsync((await findAsync(storage)) with { State = ProjectionCopyState.Removing }, default)).ShouldBeTrue();
            await storage.RemoveAsync(await findAsync(storage), default);
        }
    }

    // What a rebuild by identity in place, and the build of a copy by identity, have stored of their progress
    private Task plansAsync() => ExecuteAsync(string.Concat(new[] { Name + ":All", Name + ":All:red", Name + "~copy:All", Name + "~copy:All:red" }.Select(x =>
        $"insert into {Live}.mt_rebuild_plan (shard_name, tenant_id, ceiling, status) values ('{x}', '*DEFAULT*', 10, 'running') on conflict do nothing; " +
        $"insert into {Live}.mt_rebuild_queue (shard_name, tenant_id, ordinal, stream_id) values ('{x}', '*DEFAULT*', 1, 'a') on conflict do nothing; ")));

    private Task<List<string>> plannedAsync() => ListAsync(
        $"select shard_name from {Live}.mt_rebuild_plan union all select shard_name from {Live}.mt_rebuild_queue order by 1");

    [Fact]
    public async Task the_plan_of_a_copy_that_is_built_by_identity_goes_with_the_copy()
    {
        var (_, storage) = await buildAsync();

        // A new copy that found the plan of an earlier one would skip the identities that were done then
        await plansAsync();
        (await storage.CreateAsync(newRecord(), default)).Problems.ShouldBeEmpty();
        (await plannedAsync()).ShouldBe([$"{Name}:All", $"{Name}:All", $"{Name}:All:red", $"{Name}:All:red"]);

        await plansAsync();
        (await storage.TryUpdateAsync((await findAsync(storage)) with { State = ProjectionCopyState.Removing }, default)).ShouldBeTrue();
        await storage.RemoveAsync(await findAsync(storage), default);
        (await plannedAsync()).ShouldBe([$"{Name}:All", $"{Name}:All", $"{Name}:All:red", $"{Name}:All:red"]);
    }

    [Fact]
    public async Task one_copy_of_a_projection_at_a_time()
    {
        var (_, storage) = await buildAsync();
        (await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => storage.CreateAsync(newRecord(), default)))).Count(x => x.Ok).ShouldBe(1);
        codes((await storage.CreateAsync(newRecord(), default)).Problems).ShouldBe("copy-exists");
    }

    [Fact]
    public async Task who_read_an_older_record_does_not_change_it()
    {
        var (_, storage) = await buildAsync();
        await storage.CreateAsync(newRecord(), default);
        var read = await findAsync(storage);
        (await storage.TryUpdateAsync(read with { ReadySince = DateTimeOffset.UtcNow }, default)).ShouldBeTrue();
        (await storage.TryUpdateAsync(read with { ReadySince = null }, default)).ShouldBeFalse();
        var now = await findAsync(storage);
        now.ReadySince.ShouldNotBeNull();
        now.Revision.ShouldBe(read.Revision + 1);

        // And a switch with it doesn't switch
        (await storage.SwitchAsync(new ProjectionSwitchRequest(read, read, [], 5.Seconds()), default)).Outcome.ShouldBe(ProjectionSwitchOutcome.NotSwitching);
    }

    [Fact]
    public async Task a_report_carries_the_time_of_the_database_and_needs_a_copy()
    {
        var (_, storage) = await buildAsync();
        var report = new ProjectionCopyShard { ProjectionName = Name, Version = 0, ShardIdentity = Name + ":All", Stage = ProjectionCopyStage.Following, CopyPosition = 7 };
        await storage.ReportShardAsync(report, default);
        (await storage.FetchAsync(default)).Shards.ShouldBeEmpty();

        await storage.CreateAsync(newRecord(), default);
        await storage.ReportShardAsync(report, default);
        await storage.ReportShardAsync(report with { CopyPosition = 8 }, default);
        var snapshot = await storage.FetchAsync(default);
        var stored = snapshot.Shards.Single();
        stored.CopyPosition.ShouldBe(8);
        stored.Stage.ShouldBe(ProjectionCopyStage.Following);
        stored.ReportedAt!.Value.ShouldBeInRange(snapshot.Now - 10.Seconds(), snapshot.Now);
    }

    [Fact]
    public async Task what_is_in_the_way_of_a_switch_days_later_is_said_before_the_copy_is_built()
    {
        var (_, storage) = await buildAsync();
        await ExecuteAsync($"create view {Live}.v as select id from {Live}.mt_doc_swaptrip; create schema if not exists {Shadow}; create table {Shadow}.mt_doc_swapdriver (id int)");
        codes((await storage.CheckAsync(Name, 0, default)).Problems).ShouldBe("shadow-schema-in-use,view");
        codes((await storage.CreateAsync(newRecord(), default)).Problems).ShouldBe("shadow-schema-in-use,view");
        (await storage.FetchAsync(default)).Records.ShouldBeEmpty();
        (await ScalarAsync<long>($"select count(*) from pg_class where relnamespace = '{Shadow}'::regnamespace and relkind = 'r'")).ShouldBe(1);
    }

    [Theory]
    [InlineData("table {0}.mt_doc_swapdriver")]
    [InlineData("tables in schema {0}")]
    [InlineData("all tables")]
    public async Task a_publication_with_a_live_table_is_said_before_the_copy_is_built(string what)
    {
        if (what.StartsWith("tables in schema")) await SkipBeforePostgreSql15Async();
        var (_, storage) = await buildAsync();
        await ExecuteAsync($"set client_min_messages = error; create publication {Publication} for {string.Format(what, Live)}");
        try
        {
            var problem = (await storage.CreateAsync(newRecord(), default)).Problems.ShouldHaveSingleItem();
            problem.Code.ShouldBe("publication");
            problem.Message.ShouldContain(Publication);
            (await storage.FetchAsync(default)).Records.ShouldBeEmpty();
            (await ScalarAsync<long>($"select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = '{Shadow}'")).ShouldBe(0);

            // The way out for all three: a publication that lists the other tables
            await ExecuteAsync($"set client_min_messages = error; drop publication {Publication}; create publication {Publication} for table {Live}.mt_events");
            (await storage.CreateAsync(newRecord(), default)).Problems.ShouldBeEmpty();
        }
        finally
        {
            await ExecuteAsync($"drop publication if exists {Publication}");
        }
    }

    [Fact]
    public async Task a_deployment_that_changed_the_tables_is_told_so()
    {
        var (_, storage) = await buildAsync();
        await storage.CreateAsync(newRecord(), default);

        var changed = buildStore(opts => opts.Projections.CompositeProjectionFor(Name, x => x.Add<SwapTripProjection>()), projections: false);
        var check = await storageOf(changed).CheckAsync(Name, 0, default);
        check.Problems.Single(x => x.Code == "tables-differ").Message.ShouldContain("mt_doc_swapdriver");

        // The copy is still found, with the tables it was made with
        var removing = await findAsync(storageOf(changed));
        await storageOf(changed).RemoveAsync(removing, default);
        (await ScalarAsync<long>($"select count(*) from pg_class where relnamespace = '{Shadow}'::regnamespace")).ShouldBe(0);
    }

    [Fact]
    public async Task documents_that_only_one_side_has()
    {
        var (store, storage) = await buildAsync();
        await storage.CreateAsync(newRecord(), default);
        await storeAsync(storage.StoreFor(await findAsync(storage)), 1, "Bob", "Carl");
        await storeAsync(store, 1, "Dora");
        await progressAsync("~copy", 10);

        var check = await storage.CompareDocumentsAsync(await findAsync(storage), default);
        check.Problems.ShouldBeEmpty();
        var only = check.Notices.Single(x => x.Code == ProjectionCopyCodes.DocumentsOnlyInCopy);
        only.Count.ShouldBe(2);
        only.Member.ShouldBe("SwapDriver");
        only.NeedsPerson.ShouldBeTrue();
        only.Message.ShouldContain("Bob");
        check.Notices.Single(x => x.Code == ProjectionCopyCodes.DocumentsOnlyInLive).Count.ShouldBe(1);

        await storeAsync(store, 1, "Bob", "Carl");
        await storeAsync(storage.StoreFor(await findAsync(storage)), 1, "Dora");
        (await storage.CompareDocumentsAsync(await findAsync(storage), default)).Notices.ShouldBeEmpty();
    }

    // The copy is always a little behind. What it only has not got to yet is no difference
    [Fact]
    public async Task a_document_the_copy_is_about_to_store_is_no_difference()
    {
        var (store, storage) = await buildAsync();
        await storage.CreateAsync(newRecord(), default);
        var copy = storage.StoreFor(await findAsync(storage));
        await storeAsync(copy, 1);
        await progressAsync("~copy", 9);
        await storeAsync(store, 1, "Eve");

        var comparing = storage.CompareDocumentsAsync(await findAsync(storage), default);
        await Task.Delay(500.Milliseconds());
        comparing.IsCompleted.ShouldBeFalse();
        await storeAsync(copy, 1, "Eve");
        await progressAsync("~copy", 10);
        (await comparing).Notices.ShouldBeEmpty();
    }

    public static TheoryData<string, string, string> Unsupported => new()
    {
        { "nothing", "unknown-projection", null },
        { "events", "unsupported-projection", null },
        { "inline", "unsupported-projection", null },
        { "store", "own-sessions", "AllowOwnSessions" },
        { "shared", "shared-document", "OtherSwapTrip" },
        { "member", "unsupported-projection", "SwapEvents" },
        { "keep", "unsupported-projection", "turn KeepUnchangedMembers off" },
        { "nested", "unsupported-projection", "directly to SwapTrips" }
    };

    [Theory]
    [MemberData(nameof(Unsupported))]
    public async Task projections_that_can_not_have_a_copy(string projection, string code, string text)
    {
        var name = "SwapTrip";
        var store = buildStore(opts =>
        {
            switch (projection)
            {
                case "events":
                    opts.Projections.Add(new SwapEventProjection(), ProjectionLifecycle.Async);
                    name = "SwapEvents";
                    break;
                case "inline":
                    opts.Projections.Add(new SwapTripProjection(), ProjectionLifecycle.Inline);
                    break;
                case "store":
                    opts.Projections.Add(new ProjectionWithAStore(null), ProjectionLifecycle.Async);
                    break;
                case "shared":
                    opts.Projections.Add(new SwapTripProjection(), ProjectionLifecycle.Async);
                    opts.Projections.Add(new OtherSwapTripProjection(), ProjectionLifecycle.Async);
                    break;
                case "member":
                    opts.Projections.CompositeProjectionFor(Name, x =>
                    {
                        x.Add<SwapTripProjection>();
                        x.Add(new SwapEventProjection());
                    });
                    name = Name;
                    break;
                case "nested":
                    opts.Projections.CompositeProjectionFor(Name, x =>
                    {
                        x.Add<SwapTripProjection>();
                        x.Add(new CompositeProjection<IDocumentOperations, IQuerySession>("Inner"));
                    });
                    name = Name;
                    break;
                case "keep":
                    opts.Projections.CompositeProjectionFor(Name, x =>
                    {
                        x.KeepUnchangedMembers = true;
                        x.Add<SwapTripProjection>();
                        x.Add<SwapDriverProjection>();
                    });
                    name = Name;
                    break;
            }
        }, projections: false);

        var check = await storageOf(store).CheckAsync(name, versionOf(name), default);
        codes(check.Problems).ShouldBe(code);
        if (text != null) check.Problems[0].Message.ShouldContain(text);
        if (projection == "member") check.Problems[0].Member.ShouldBe("SwapEvents");
        codes((await storageOf(store).CreateAsync(newRecord(name), default)).Problems).ShouldBe(code);
    }

    [Fact]
    public async Task keeping_unchanged_members_has_no_effect_with_a_second_stage_and_refuses_nothing()
    {
        var store = buildStore(opts => opts.Projections.CompositeProjectionFor(Name, x =>
        {
            x.KeepUnchangedMembers = true;
            x.Add<SwapTripProjection>();
            x.Add<SwapDriverProjection>(2);
        }), projections: false);
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await storageOf(store).CreateAsync(newRecord(), default)).Problems.ShouldBeEmpty();
    }

    // The way around the refusal is to turn it off. That alone may not look like other code to anything that compares
    [Fact]
    public async Task keeping_unchanged_members_is_not_part_of_the_definition()
    {
        DocumentStore build(bool keep) => buildStore(opts => opts.Projections.CompositeProjectionFor(Name, x =>
        {
            x.KeepUnchangedMembers = keep;
            x.Add<SwapTripProjection>();
            x.Add<SwapDriverProjection>();
        }), projections: false);
        string definitionOf(DocumentStore store) => ((IEventStore)store).ProjectionDefinitions().Single(x => x.Name == Name).ToJson();

        var turnedOff = build(false);
        definitionOf(turnedOff).ShouldBe(definitionOf(build(true)));

        await turnedOff.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await storageOf(turnedOff).CreateAsync(newRecord(), default)).Problems.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_projection_that_may_use_its_own_sessions()
    {
        var store = buildStore(opts =>
        {
            opts.Projections.Add(new ProjectionWithAStore(null), ProjectionLifecycle.Async);
            opts.Projections.Switchover.AllowOwnSessions<ProjectionWithAStore>();
        }, projections: false);
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await storageOf(store).CheckAsync("SwapTrip", 1, default)).Problems.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_process_that_died_after_the_commit_leaves_partitions_that_the_next_one_moves()
    {
        var (store, storage) = await buildAsync(opts => opts.Policies.AllDocumentsAreMultiTenantedWithPartitioning(x => x.ByList().AddPartition("red", "red").AddPartition("blue", "blue")));
        await storage.CreateAsync(newRecord(), default);
        await progressAsync("~copy", 10);

        // As if it had died: the switch is committed and its connection is gone
        storage.BeforeCommit = async (conn, tx) =>
        {
            await tx.CommitAsync();
            await conn.CloseAsync();
        };
        await Should.ThrowAsync<Exception>(() => switchAsync(storage));
        (await ScalarAsync<bool>($"select following from {Live}.mt_projection_copies")).ShouldBeTrue();
        const string parts = "select n.nspname::text from pg_inherits i join pg_class c on c.oid = i.inhrelid join pg_namespace n on n.oid = c.relnamespace where i.inhparent = '{0}.mt_doc_swaptrip'::regclass group by 1";
        (await ListAsync(string.Format(parts, Live))).ShouldBe([Shadow]);

        // Another process looks at the records
        (await storageOf(buildStore()).FetchAsync(default)).Records.Single().State.ShouldBe(ProjectionCopyState.Switched);
        (await ListAsync(string.Format(parts, Live))).ShouldBe([Live]);
        (await ListAsync(string.Format(parts, Retired))).ShouldBe([Retired]);
        (await ScalarAsync<bool>($"select following from {Live}.mt_projection_copies")).ShouldBeFalse();
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task whoever_reads_all_progress_does_not_see_the_shards_of_a_copy()
    {
        var (store, storage) = await buildAsync();
        await storage.CreateAsync(newRecord(), default);
        await progressAsync("~copy", 7);
        var progress = await store.Advanced.AllProjectionProgress();
        progress.Select(x => x.ShardName).Order().ShouldBe(["SwapDriver:All", "SwapTrip:All", "SwapTrips:All"]);
        (await store.Storage.Database.ProjectionProgressFor(ShardName.Compose(Name, version: 0).ForCopy())).ShouldBe(7);
    }

    [Fact]
    public async Task a_stream_is_not_compacted_before_the_copy_has_its_events()
    {
        var (store, storage) = await buildAsync();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(_id, Enumerable.Range(0, 5).Select(_ => (object)new SwapDriven("Ann", 1)));
            await session.SaveChangesAsync();
        }

        await storage.CreateAsync(newRecord(), default);
        await progressAsync("~copy", 3);
        await using var compacting = store.LightweightSession();
        (await Should.ThrowAsync<InvalidOperationException>(() => compacting.Events.CompactStreamAsync<SwapTrip>(_id))).Message.ShouldContain($"{Name}~copy:All (at 3)");
        await progressAsync("~copy", 10);
        await compacting.Events.CompactStreamAsync<SwapTrip>(_id);
        await compacting.SaveChangesAsync();
        (await ScalarAsync<long>($"select count(*) from {Live}.mt_events")).ShouldBe(1);
    }

    [Theory]
    [InlineData("documents")]
    [InlineData("events")]
    [InlineData("everything")]
    public async Task emptying_the_database_takes_the_copies_with_it(string what)
    {
        var (store, storage) = await buildAsync();
        await storage.CreateAsync(newRecord(), default);
        await progressAsync("~copy", 10);
        (await switchAsync(storage)).Problems.ShouldBeEmpty();
        await plansAsync();
        await (what switch
        {
            "documents" => store.Advanced.Clean.DeleteAllDocumentsAsync(),
            "events" => store.Advanced.Clean.DeleteAllEventDataAsync(),
            _ => store.Advanced.Clean.CompletelyRemoveAllAsync()
        });

        (await ScalarAsync<long>($"select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname in ('{Shadow}', '{Retired}')")).ShouldBe(0);
        if (what == "everything") return;

        (await plannedAsync()).ShouldNotContain($"{Name}~copy:All");
        (await storage.FetchAsync(default)).Records.ShouldBeEmpty();
        (await storage.ReadGenerationAsync(ShardName.Compose(Name, version: 0), default)).ShouldBe(1);
        (await storage.CreateAsync(newRecord(), default)).Problems.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_database_without_the_tables_of_this_version()
    {
        await buildStore().Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await ExecuteAsync($"drop table {Live}.mt_projection_copies");
        var storage = storageOf(buildStore(opts => opts.AutoCreateSchemaObjects = JasperFx.AutoCreate.None));
        (await Should.ThrowAsync<InvalidOperationException>(() => storage.FetchAsync(default))).Message.ShouldContain("Apply the schema changes");
    }

    [Fact]
    public async Task nothing_of_it_without_turning_it_on()
    {
        var store = SeparateStore(_ => { });
        ((IEventStore)store).SupportsProjectionSwitchovers.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => storageOf(store)).Message.ShouldContain("EnableSwitchover");
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await ScalarAsync<long>($"select count(*) from pg_class where relnamespace = '{Live}'::regnamespace and relname like 'mt_projection_%'")).ShouldBe(0);
    }
}
