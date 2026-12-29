#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EventSourcingTests.Parking;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Daemon.Rebuilds;
using Marten.Events.Projections;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Xunit;

namespace EventSourcingTests.Daemon;

#region sample_rebuild_strategy_by_identity_on_a_projection
public partial class LedgerProjection: SingleStreamProjection<GuidLedger, Guid>
{
    public LedgerProjection()
    {
        // Rebuild this projection one stream at a time
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;

        // How many streams are loaded, folded and committed together. 100 is the default.
        Options.RebuildByIdentityPageSize = 200;
    }
}
#endregion

/// <summary>
/// marten#6518: what the shared <c>RebuildByIdentityCompliance</c> suite can't see of Marten's rebuild by identity:
/// the rows in <c>mt_rebuild_plan</c> and <c>mt_rebuild_queue</c>, string stream identities, the order of a conjoined
/// queue, natural keys, and a database per tenant.
/// </summary>
public class rebuilding_by_identity: OneOffConfigurationsContext
{
    private static readonly TimeSpan Generous = 60.Seconds();

    private readonly List<(string Tenant, object Stream)> _poisoned = new();

    private new DocumentStore StoreOptions(Action<StoreOptions> configure, bool cleanAll = true)
        => base.StoreOptions(opts =>
        {
            #region sample_default_rebuild_strategy_by_identity
            // Every projection that can be rebuilt by identity is, unless it says otherwise
            opts.Projections.DefaultRebuildStrategy = RebuildStrategy.ByIdentity;
            #endregion

            // A failing identity stops the rebuild here. Marten's default parks it and carries on.
            opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Pause;
            opts.Projections.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;

            configure(opts);
            opts.Projections.SlowPollingTime = 100.Milliseconds();
            opts.Projections.FastPollingTime = 50.Milliseconds();
        }, cleanAll);

    public override async ValueTask DisposeAsync()
    {
        foreach (var (tenant, stream) in _poisoned) LedgerPoison.Off(tenant, stream);
        await base.DisposeAsync();
    }

    private void poison(object stream, string tenantId = StorageConstants.DefaultTenantId)
    {
        LedgerPoison.On(tenantId, stream);
        _poisoned.Add((tenantId, stream));
    }

    private IEventDatabase theDatabase => (MartenDatabase)theStore.Storage.Database;

    private ShardName theShard => theStore.Options.Projections.All.Single().ShardNames().Single();

    private Task<RebuildByIdentityStatus?> statusAsync()
        => theDatabase.ReadRebuildByIdentityStatusAsync(theShard, TestContext.Current.CancellationToken);

    private async Task<IProjectionDaemon> aCaughtUpDaemonAsync()
    {
        var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await theStore.WaitForNonStaleProjectionDataAsync(Generous);
        return daemon;
    }

    private async Task<T> scalarAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = conn.CreateCommand();
        command.CommandText = sql.Replace("{schema}", SchemaName);
        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    private async Task<Guid> aLedgerAsync(int postings, bool broken = false, string? tenantId = null, Guid? id = null,
        string? number = null)
    {
        var stream = id ?? Guid.NewGuid();
        var events = new List<object> { new LedgerOpened(number ?? stream.ToString()) };
        events.AddRange(Enumerable.Range(0, postings).Select(_ => (object)new LedgerPosted()));
        if (broken) events.Add(new LedgerBroken());

        await using var session = tenantId == null ? theStore.LightweightSession() : theStore.LightweightSession(tenantId);
        session.Events.StartStream(stream, events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return stream;
    }

    [Fact]
    public async Task streams_with_string_identities_are_rebuilt()
    {
        StoreOptions(opts =>
        {
            opts.Events.StreamIdentity = StreamIdentity.AsString;
            opts.Projections.Snapshot<StringLedger>(SnapshotLifecycle.Async, o => o.RebuildByIdentityPageSize = 2);
        });

        var keys = Enumerable.Range(0, 5).Select(i => $"ledger-{i}-{Guid.NewGuid():N}").ToArray();
        for (var i = 0; i < keys.Length; i++)
        {
            await using var session = theStore.LightweightSession();
            session.Events.StartStream(keys[i],
                new object[] { new LedgerOpened(keys[i]) }.Concat(Enumerable.Range(0, i + 1)
                    .Select(_ => (object)new LedgerPosted())).ToArray());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await aCaughtUpDaemonAsync();

        await using (var session = theStore.LightweightSession())
        {
            foreach (var key in keys) session.Store(new StringLedger { Id = key, Postings = 999 });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);

        await using var query = theStore.QuerySession();
        for (var i = 0; i < keys.Length; i++)
        {
            (await query.LoadAsync<StringLedger>(keys[i], TestContext.Current.CancellationToken)).ShouldNotBeNull()
                .Postings.ShouldBe(i + 1);
        }

        var status = (await statusAsync()).ShouldNotBeNull();
        status.State.ShouldBe(RebuildByIdentityState.Completed);
        (status.Total, status.Completed, status.Failed).ShouldBe((5, 5, 0));

        // mt_rebuild_plan has no column for it
        status.EventsApplied.ShouldBeNull();
    }

    [Fact]
    public async Task a_page_leaves_the_queue_as_it_commits_and_the_end_marks_the_shard_continuous()
    {
        StoreOptions(opts =>
            opts.Projections.Snapshot<GuidLedger>(SnapshotLifecycle.Async, o => o.RebuildByIdentityPageSize = 2));

        // Newest first in pages of two: (4, 3), then (2, 1) which fails on 2, then (0)
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++) ids.Add(await aLedgerAsync(i, broken: i == 2));

        using var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await theDatabase.ProjectionProgressFor(theShard, TestContext.Current.CancellationToken);
        ceiling.ShouldBeGreaterThan(0);

        poison(ids[2]);
        await Should.ThrowAsync<Exception>(() =>
            daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken));
        LedgerPoison.Off(StorageConstants.DefaultTenantId, ids[2]);

        // The two finished identities are gone from the queue, and their documents are there
        (await scalarAsync<long>("select count(*) from {schema}.mt_rebuild_queue")).ShouldBe(3);
        (await scalarAsync<long>("select count(*) from {schema}.mt_rebuild_queue where status <> 'pending'")).ShouldBe(0);
        (await scalarAsync<string>("select stream_id from {schema}.mt_rebuild_queue order by ordinal limit 1"))
            .ShouldBe(ids[2].ToString("D"));
        (await scalarAsync<int>($"select attempts from {{schema}}.mt_rebuild_queue where stream_id = '{ids[2]:D}'"))
            .ShouldBe(1);
        (await scalarAsync<string>($"select last_error from {{schema}}.mt_rebuild_queue where stream_id = '{ids[2]:D}'"))
            .ShouldContain("poisoned");

        #region sample_read_rebuild_by_identity_status
        var database = (MartenDatabase)theStore.Storage.Database;
        var stored = await database.ReadRebuildByIdentityStatusAsync(new ShardName("GuidLedger"));

        // stored.State is Seeding, Rebuilding, Completed or Abandoned
        // stored.Total, stored.Completed and stored.Failed count identities
        // stored.Ceiling is the event sequence the rebuild goes up to
        #endregion

        stored.ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Rebuilding);

        var interrupted = (await statusAsync()).ShouldNotBeNull();
        (interrupted.State, interrupted.Total, interrupted.Completed).ShouldBe((RebuildByIdentityState.Rebuilding, 5, 2));
        interrupted.Ceiling.ShouldBe(ceiling);
        (await theDatabase.ProjectionProgressFor(theShard, TestContext.Current.CancellationToken)).ShouldBe(0);

        await using (var query = theStore.QuerySession())
        {
            (await query.LoadAsync<GuidLedger>(ids[4], TestContext.Current.CancellationToken)).ShouldNotBeNull();
            (await query.LoadAsync<GuidLedger>(ids[3], TestContext.Current.CancellationToken)).ShouldNotBeNull();
            (await query.LoadAsync<GuidLedger>(ids[1], TestContext.Current.CancellationToken)).ShouldBeNull();
        }

        #region sample_resume_rebuild_by_identity
        // Do the rest of an interrupted rebuild, up to the ceiling it started with
        await daemon.ResumeRebuildAsync("GuidLedger", tenantId: null, TestContext.Current.CancellationToken);
        #endregion

        (await scalarAsync<long>("select count(*) from {schema}.mt_rebuild_queue")).ShouldBe(0);
        var finished = (await statusAsync()).ShouldNotBeNull();
        (finished.State, finished.Total, finished.Completed).ShouldBe((RebuildByIdentityState.Completed, 5, 5));
        finished.StartedAt.ShouldBe(interrupted.StartedAt);

        (await theDatabase.ProjectionProgressFor(theShard, TestContext.Current.CancellationToken)).ShouldBe(ceiling);
        (await scalarAsync<string>(
                $"select mode from {{schema}}.mt_event_progression where name = '{theShard.Identity}'"))
            .ShouldBe("continuous");

        await using (var query = theStore.QuerySession())
        {
            for (var i = 0; i < ids.Count; i++)
            {
                // The broken event counts as a posting once it applies
                (await query.LoadAsync<GuidLedger>(ids[i], TestContext.Current.CancellationToken)).ShouldNotBeNull()
                    .Postings.ShouldBe(i == 2 ? 3 : i);
            }
        }

        // A reset of the event data takes the plans with it
        await theStore.Advanced.Clean.DeleteAllEventDataAsync(TestContext.Current.CancellationToken);
        (await statusAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task abandoning_removes_the_queue_and_the_documents_and_keeps_the_plan_until_a_rebuild()
    {
        StoreOptions(opts =>
            opts.Projections.Snapshot<GuidLedger>(SnapshotLifecycle.Async, o => o.RebuildByIdentityPageSize = 1));

        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++) ids.Add(await aLedgerAsync(i, broken: i == 1));

        using var daemon = await aCaughtUpDaemonAsync();

        poison(ids[1]);
        await Should.ThrowAsync<Exception>(() =>
            daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken));
        LedgerPoison.Off(StorageConstants.DefaultTenantId, ids[1]);

        (await scalarAsync<long>("select count(*) from {schema}.mt_rebuild_queue")).ShouldBe(2);

        #region sample_abandon_rebuild_by_identity
        // Give up an interrupted rebuild. The projection is left empty and stopped, until it is rebuilt.
        await daemon.AbandonRebuildAsync("GuidLedger", tenantId: null, TestContext.Current.CancellationToken);
        #endregion

        // The plan stays, as abandoned, and its queue is gone
        (await statusAsync()).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Abandoned);
        (await scalarAsync<long>("select count(*) from {schema}.mt_rebuild_plan")).ShouldBe(1);
        (await scalarAsync<long>("select count(*) from {schema}.mt_rebuild_queue")).ShouldBe(0);
        (await theDatabase.ProjectionProgressFor(theShard, TestContext.Current.CancellationToken)).ShouldBe(0);

        await using (var query = theStore.QuerySession())
        {
            foreach (var id in ids)
            {
                (await query.LoadAsync<GuidLedger>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
            }
        }

        // The shard doesn't start over an empty projection, which would run every side effect again
        (await Should.ThrowAsync<ShardStartException>(() =>
                daemon.StartAgentAsync(theShard, TestContext.Current.CancellationToken)))
            .Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);

        // A rebuild replaces the abandoned plan
        await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);
        var status = (await statusAsync()).ShouldNotBeNull();
        (status.State, status.Total, status.Completed).ShouldBe((RebuildByIdentityState.Completed, 3, 3));
    }

    [Fact]
    public async Task a_projection_asks_for_it_in_its_own_options()
    {
        // No store default here: only the projection says so
        base.StoreOptions(opts =>
        {
            opts.Projections.Add(new LedgerProjection(), ProjectionLifecycle.Async);
            opts.Projections.SlowPollingTime = 100.Milliseconds();
            opts.Projections.FastPollingTime = 50.Milliseconds();
        });

        theStore.Options.Projections.DefaultRebuildStrategy.ShouldBe(RebuildStrategy.BySequence);

        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++) ids.Add(await aLedgerAsync(i));

        using var daemon = await aCaughtUpDaemonAsync();
        await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);

        // A plan is only ever stored by a rebuild that went by identity
        var status = (await statusAsync()).ShouldNotBeNull();
        (status.State, status.Total, status.Completed).ShouldBe((RebuildByIdentityState.Completed, 3, 3));

        await using var query = theStore.QuerySession();
        for (var i = 0; i < ids.Count; i++)
        {
            (await query.LoadAsync<GuidLedger>(ids[i], TestContext.Current.CancellationToken)).ShouldNotBeNull()
                .Postings.ShouldBe(i);
        }
    }

    [Fact]
    public async Task every_tenant_of_a_conjoined_store_has_its_own_plan_and_its_own_queue()
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Policies.AllDocumentsAreMultiTenanted();
            opts.Projections.Snapshot<GuidLedger>(SnapshotLifecycle.Async, o => o.RebuildByIdentityPageSize = 1);
        });

        // The same stream id in two tenants is two identities. Oldest first: red/shared, blue/shared, red/other
        var shared = Guid.NewGuid();
        await aLedgerAsync(2, tenantId: "red", id: shared);
        await aLedgerAsync(1, tenantId: "blue", id: shared);
        var other = await aLedgerAsync(0, tenantId: "red");

        using var daemon = await aCaughtUpDaemonAsync();
        await daemon.StopAllAsync();

        var source = ((IEventStore)theStore).RebuildByIdentitySourceFor(theDatabase);
        var ceiling = await theDatabase.FetchHighestEventSequenceNumber(TestContext.Current.CancellationToken);
        var plans = await source.PrepareAsync(new RebuildByIdentityRequest(theShard, ceiling, IdentityAccess.SingleStream)
        {
            IdentityType = typeof(Guid),
            EventTypes = [typeof(LedgerOpened), typeof(LedgerPosted), typeof(LedgerBroken)]
        }, TestContext.Current.CancellationToken);

        // One plan for each tenant, stored under the tenant, with one ceiling and one start
        plans.Select(x => (x.TenantId, x.Status.Total)).ShouldBe([("blue", 1L), ("red", 2L)]);
        plans.Select(x => x.Ceiling).Distinct().Single().ShouldBe(ceiling);
        plans.Select(x => x.Status.StartedAt).Distinct().Count().ShouldBe(1);
        (await scalarAsync<long>("select count(*) from {schema}.mt_rebuild_plan where tenant_id in ('blue', 'red')"))
            .ShouldBe(2);

        var stored = await theDatabase.ReadRebuildByIdentityPlansAsync(theShard, TestContext.Current.CancellationToken);
        stored.Select(x => x.TenantId).ShouldBe(["blue", "red"]);
        var rolledUp = (await statusAsync()).ShouldNotBeNull();
        (rolledUp.State, rolledUp.Total, rolledUp.Plans, rolledUp.TenantId)
            .ShouldBe((RebuildByIdentityState.Rebuilding, 3, 2, null));

        // Each plan numbers its own queue from 1, newest first
        var blue = await source.NextIdentitiesAsync(plans[0], null, 10, TestContext.Current.CancellationToken);
        blue.Select(x => (x.TenantId, x.Identity, x.Ordinal)).ShouldBe([("blue", shared.ToString("D"), 1L)]);
        var red = await source.NextIdentitiesAsync(plans[1], null, 10, TestContext.Current.CancellationToken);
        red.Select(x => (x.TenantId, x.Identity, x.Ordinal)).ShouldBe([
            ("red", other.ToString("D"), 1L),
            ("red", shared.ToString("D"), 2L)
        ]);

        // From a ticket on, as a seek on the key, and never into another tenant's queue
        (await source.NextIdentitiesAsync(plans[1], red[0], 1, TestContext.Current.CancellationToken)).Single()
            .ShouldBe(red[1]);
        (await source.NextIdentitiesAsync(plans[1], red[1], 10, TestContext.Current.CancellationToken)).ShouldBeEmpty();
        (await source.NextIdentitiesAsync(plans[0], blue[0], 10, TestContext.Current.CancellationToken)).ShouldBeEmpty();

        // Blue's page gets blue's events only, though red has a stream with the same id
        var loaded = await source.LoadEventsAsync(plans[0], blue, TestContext.Current.CancellationToken);
        loaded.Single().Events.Count.ShouldBe(2);
        loaded.Single().Events.ShouldAllBe(x => x.TenantId == "blue");
        (await source.LoadEventsAsync(plans[1], red, TestContext.Current.CancellationToken))
            .Select(x => x.Events.Count).ShouldBe([1, 3]);

        await source.AbandonAsync(theShard, TestContext.Current.CancellationToken);
        (await scalarAsync<long>("select count(*) from {schema}.mt_rebuild_queue")).ShouldBe(0);
        (await scalarAsync<long>("select count(*) from {schema}.mt_rebuild_plan")).ShouldBe(0);

        await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);

        await using var inRed = theStore.QuerySession("red");
        await using var inBlue = theStore.QuerySession("blue");
        (await inRed.LoadAsync<GuidLedger>(shared, TestContext.Current.CancellationToken)).ShouldNotBeNull().Postings.ShouldBe(2);
        (await inBlue.LoadAsync<GuidLedger>(shared, TestContext.Current.CancellationToken)).ShouldNotBeNull().Postings.ShouldBe(1);
        (await inRed.LoadAsync<GuidLedger>(other, TestContext.Current.CancellationToken)).ShouldNotBeNull().Postings.ShouldBe(0);
        (await inBlue.LoadAsync<GuidLedger>(other, TestContext.Current.CancellationToken)).ShouldBeNull();

        var status = (await statusAsync()).ShouldNotBeNull();
        (status.State, status.Total, status.Completed, status.Plans)
            .ShouldBe((RebuildByIdentityState.Completed, 3, 3, 2));
    }

    [Fact]
    public async Task a_page_of_a_plan_that_was_replaced_does_not_commit_into_the_new_plan()
    {
        StoreOptions(opts =>
            opts.Projections.Snapshot<GuidLedger>(SnapshotLifecycle.Async, o => o.RebuildByIdentityPageSize = 2));

        var id = await aLedgerAsync(1);
        using var daemon = await aCaughtUpDaemonAsync();
        await daemon.StopAllAsync();

        var store = (IEventStore<IDocumentOperations, IQuerySession>)theStore;
        var source = store.RebuildByIdentitySourceFor(theDatabase);
        var ceiling = await theDatabase.FetchHighestEventSequenceNumber(TestContext.Current.CancellationToken);
        var request = new RebuildByIdentityRequest(theShard, ceiling, IdentityAccess.SingleStream)
        {
            IdentityType = typeof(Guid),
            EventTypes = [typeof(LedgerOpened), typeof(LedgerPosted), typeof(LedgerBroken)]
        };

        // A runner holds a page of the first plan
        var old = (await source.PrepareAsync(request, TestContext.Current.CancellationToken)).Single();
        var page = await source.NextIdentitiesAsync(old, null, 2, TestContext.Current.CancellationToken);

        // Somebody starts over: the new plan numbers its queue from 1 again, so the old ticket is pending in it
        await source.BeginAbandonAsync(theShard, TestContext.Current.CancellationToken);
        await aLedgerAsync(1);
        var replaced = (await source.PrepareAsync(request with { Ceiling = ceiling + 2 },
            TestContext.Current.CancellationToken)).Single();
        replaced.Resumed.ShouldBeFalse();

        async Task completeAsync(RebuildByIdentityPlan plan, IReadOnlyList<RebuildIdentityTicket> tickets)
        {
            var range = new EventRange(theShard, plan.Ceiling) { WritesProgression = false, Events = [] };
            await using var batch = await store.StartProjectionBatchAsync(range, theDatabase,
                ShardExecutionMode.Rebuild, new AsyncOptions(), TestContext.Current.CancellationToken);
            source.EnlistCompletion(batch, plan, tickets.Select(x => new RebuildIdentityOutcome(x, 2)).ToList());
            await batch.ExecuteAsync(TestContext.Current.CancellationToken);
        }

        (await Should.ThrowAsync<Exception>(() => completeAsync(old, page)))
            .ToString().ShouldContain("is no longer in progress");

        // The new plan is as it was
        var status = (await statusAsync()).ShouldNotBeNull();
        (status.State, status.Total, status.Completed).ShouldBe((RebuildByIdentityState.Rebuilding, 2, 0));
        (await scalarAsync<long>("select count(*) from {schema}.mt_rebuild_queue")).ShouldBe(2);
        (await scalarAsync<long>($"select count(*) from {{schema}}.mt_rebuild_queue where stream_id = '{id:D}'"))
            .ShouldBe(1);

        // And a page of the plan itself commits once. A second runner with the same page fails as a whole.
        var current = await source.NextIdentitiesAsync(replaced, null, 1, TestContext.Current.CancellationToken);
        await completeAsync(replaced, current);
        (await Should.ThrowAsync<Exception>(() => completeAsync(replaced, current)))
            .ToString().ShouldContain("no longer pending");

        (await statusAsync()).ShouldNotBeNull().Completed.ShouldBe(1);

        // No page moved the shard's progression, which is where the daemon left it before these plans
        (await theDatabase.ProjectionProgressFor(theShard, TestContext.Current.CancellationToken)).ShouldBe(ceiling);
    }

    [Fact]
    public async Task an_unreadable_event_the_rebuild_skips_is_left_out_and_dead_lettered()
    {
        StoreOptions(opts =>
        {
            opts.Projections.RebuildErrors.SkipSerializationErrors = true;
            opts.Projections.Snapshot<GuidLedger>(SnapshotLifecycle.Async, o => o.RebuildByIdentityPageSize = 2);
        });

        var damaged = await aLedgerAsync(3);
        var whole = await aLedgerAsync(1);
        using var daemon = await aCaughtUpDaemonAsync();

        long sequence;
        await using (var query = theStore.QuerySession())
        {
            var stream = await query.Events.FetchStreamAsync(damaged, token: TestContext.Current.CancellationToken);
            sequence = stream.Last(x => x.Data is LedgerPosted).Sequence;
        }

        // No event type deserializes from a string
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = conn.CreateCommand();
            command.CommandText = $"update {SchemaName}.mt_events set data = '\"unreadable\"'::jsonb where seq_id = {sequence}";
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);

        await using var session = theStore.QuerySession();
        (await session.LoadAsync<GuidLedger>(damaged, TestContext.Current.CancellationToken)).ShouldNotBeNull()
            .Postings.ShouldBe(2);
        (await session.LoadAsync<GuidLedger>(whole, TestContext.Current.CancellationToken)).ShouldNotBeNull()
            .Postings.ShouldBe(1);

        var status = (await statusAsync()).ShouldNotBeNull();
        (status.State, status.Completed, status.Failed).ShouldBe((RebuildByIdentityState.Completed, 2, 0));

        // Recorded by the daemon after the page committed, once
        var letters = await session.Query<DeadLetterEvent>().Where(x => x.ProjectionName == theShard.Name)
            .ToListAsync(TestContext.Current.CancellationToken);
        letters.Count.ShouldBe(1);
        letters[0].EventSequence.ShouldBe(sequence);
    }

    [Fact]
    public async Task natural_keys_are_written_again()
    {
        StoreOptions(opts =>
            opts.Projections.Snapshot<NaturalKeyLedger>(SnapshotLifecycle.Async, o => o.RebuildByIdentityPageSize = 2));

        var numbers = Enumerable.Range(0, 3).Select(i => $"L-{i}-{Guid.NewGuid():N}").ToArray();
        var ids = new List<Guid>();
        foreach (var number in numbers) ids.Add(await aLedgerAsync(1, number: number));

        using var daemon = await aCaughtUpDaemonAsync();
        await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);

        // The teardown emptied the table, and each page wrote the keys of its own streams
        (await scalarAsync<long>("select count(*) from {schema}.mt_natural_key_naturalkeyledger")).ShouldBe(3);

        await using var session = theStore.LightweightSession();
        for (var i = 0; i < numbers.Length; i++)
        {
            (await session.Events.FetchLatest<NaturalKeyLedger, LedgerNumber>(new LedgerNumber(numbers[i]),
                TestContext.Current.CancellationToken)).ShouldNotBeNull().Id.ShouldBe(ids[i]);
        }

        (await statusAsync()).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Completed);
    }
}

/// <summary>
/// marten#6518: with a database per tenant, each database has its own plan and queue, as it has its own events.
/// The shared suite has no fact for it.
/// </summary>
public class rebuilding_by_identity_with_a_database_per_tenant: IAsyncLifetime
{
    private static readonly string[] TenantDatabases = ["rebuild_by_identity_north", "rebuild_by_identity_south"];
    private const string SchemaName = "rebuild_by_identity_per_database";
    private static readonly TimeSpan Generous = 60.Seconds();

    private readonly Dictionary<string, string> _connectionStrings = new();
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            foreach (var db in TenantDatabases)
            {
                if (!await conn.DatabaseExists(db))
                {
                    await new DatabaseSpecification().BuildDatabase(conn, db);
                }

                _connectionStrings[db] =
                    new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Database = db }
                        .ConnectionString;
            }
        }

        // The databases outlive the run, so start from an empty schema
        foreach (var connectionString in _connectionStrings.Values)
        {
            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"drop schema if exists {SchemaName} cascade";
            await cmd.ExecuteNonQueryAsync();
        }

        _store = DocumentStore.For(opts =>
        {
            opts.MultiTenantedDatabases(x =>
            {
                x.AddSingleTenantDatabase(_connectionStrings[TenantDatabases[0]], "north");
                x.AddSingleTenantDatabase(_connectionStrings[TenantDatabases[1]], "south");
            });
            opts.DatabaseSchemaName = SchemaName;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Projections.DefaultRebuildStrategy = RebuildStrategy.ByIdentity;
            opts.Projections.Snapshot<GuidLedger>(SnapshotLifecycle.Async, o => o.RebuildByIdentityPageSize = 2);
            opts.Projections.SlowPollingTime = 100.Milliseconds();
            opts.Projections.FastPollingTime = 50.Milliseconds();
        });

        await _store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
    }

    private async Task<Guid> aLedgerAsync(string tenantId, int postings)
    {
        var stream = Guid.NewGuid();
        await using var session = _store.LightweightSession(tenantId);
        session.Events.StartStream(stream,
            new object[] { new LedgerOpened(stream.ToString()) }.Concat(Enumerable.Range(0, postings)
                .Select(_ => (object)new LedgerPosted())).ToArray());
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return stream;
    }

    [Fact]
    public async Task each_database_has_its_own_plan_and_queue()
    {
        var north = new[] { await aLedgerAsync("north", 1), await aLedgerAsync("north", 2), await aLedgerAsync("north", 3) };
        var south = await aLedgerAsync("south", 4);

        using var northDaemon = await _store.BuildProjectionDaemonAsync("north");
        using var southDaemon = await _store.BuildProjectionDaemonAsync("south");
        await northDaemon.StartAllAsync();
        await southDaemon.StartAllAsync();
        await northDaemon.WaitForNonStaleData(Generous);
        await southDaemon.WaitForNonStaleData(Generous);

        var shard = _store.Options.Projections.All.Single().ShardNames().Single();
        IEventDatabase northDatabase = (MartenDatabase)await _store.Storage.FindOrCreateDatabase("north");
        IEventDatabase southDatabase = (MartenDatabase)await _store.Storage.FindOrCreateDatabase("south");

        await northDaemon.RebuildProjectionAsync(shard.Name, Generous, TestContext.Current.CancellationToken);

        var status = (await northDatabase.ReadRebuildByIdentityStatusAsync(shard, TestContext.Current.CancellationToken))
            .ShouldNotBeNull();
        (status.State, status.Total, status.Completed).ShouldBe((RebuildByIdentityState.Completed, 3, 3));
        status.Ceiling.ShouldBe(await northDatabase.FetchHighestEventSequenceNumber(TestContext.Current.CancellationToken));

        // The other database never heard of it
        (await southDatabase.ReadRebuildByIdentityStatusAsync(shard, TestContext.Current.CancellationToken))
            .ShouldBeNull();

        await southDaemon.RebuildProjectionAsync(shard.Name, Generous, TestContext.Current.CancellationToken);
        var southern = (await southDatabase.ReadRebuildByIdentityStatusAsync(shard, TestContext.Current.CancellationToken))
            .ShouldNotBeNull();
        (southern.State, southern.Total).ShouldBe((RebuildByIdentityState.Completed, 1));

        await using var northSession = _store.QuerySession("north");
        for (var i = 0; i < north.Length; i++)
        {
            (await northSession.LoadAsync<GuidLedger>(north[i], TestContext.Current.CancellationToken)).ShouldNotBeNull()
                .Postings.ShouldBe(i + 1);
        }

        await using var southSession = _store.QuerySession("south");
        (await southSession.LoadAsync<GuidLedger>(south, TestContext.Current.CancellationToken)).ShouldNotBeNull()
            .Postings.ShouldBe(4);
    }
}
