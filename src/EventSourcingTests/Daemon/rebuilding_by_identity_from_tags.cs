#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EventSourcingTests.Dcb;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Daemon;

#region sample_rebuild_strategy_by_identity_on_a_tag_projection
public class AccountStatementProjection: MultiStreamProjection<AccountStatement, Guid>
{
    public AccountStatementProjection()
    {
        // Every identity is the value of a tag, so Marten can list them...
        IdentityFromTag<BillingAccountId>();

        // ...and rebuild this projection one account at a time
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
    }

    public void Apply(ChargePosted e, AccountStatement statement) => statement.Balance -= e.Amount;

    public void Apply(PaymentReceived e, AccountStatement statement) => statement.Balance += e.Amount;

    public void Apply(FeeCharged e, AccountStatement statement) => statement.Balance -= e.Amount;
}
#endregion

public class AccountStatement
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }
}

public record Visited(bool Broken = false);

// A tag of each kind of value a document can be keyed by
public record VisitGuidTag(Guid Value);
public record VisitTextTag(string Value);
public record VisitNumberTag(int Value);
public record VisitBigNumberTag(long Value);
public record VisitDayTag(DateOnly Value);

// A strong-typed identifier, which is the document's identity itself
public record struct VisitSuiteId(Guid Value);

// A second tag that names a day
public record VisitDayAliasTag(DateOnly Value);

public abstract class Visits<TId>
{
    public TId Id { get; set; } = default!;
    public int Count { get; set; }
}

public class GuidVisits: Visits<Guid>;
public class TextVisits: Visits<string>;
public class NumberVisits: Visits<int>;
public class BigNumberVisits: Visits<long>;
public class DayVisits: Visits<DateOnly>;
public class SuiteVisits: Visits<VisitSuiteId>;

public class VisitsProjection<TDoc, TTag, TId>: SingleTagProjection<TDoc, TTag, TId>
    where TDoc : Visits<TId>, new()
    where TTag : notnull
    where TId : notnull
{
    // Only while a test says so
    public static bool IsBroken { get; set; }

    public VisitsProjection()
    {
        Name = typeof(TDoc).Name;
        IncludeType<Visited>();
    }

    public override TDoc? Evolve(TDoc? snapshot, TId id, IEvent e)
    {
        if (e.Data is not Visited visited) return snapshot;
        if (visited.Broken && IsBroken) throw new InvalidOperationException("nobody can read this entry");

        snapshot ??= new TDoc();
        snapshot.Count++;
        return snapshot;
    }
}

public class DayVisitsByEitherTagProjection: MultiStreamProjection<DayVisits, DateOnly>
{
    public DayVisitsByEitherTagProjection()
    {
        Name = nameof(DayVisits);
        IdentityFromTag<VisitDayTag>();
        IdentityFromTag<VisitDayAliasTag>();
        IncludeType<Visited>();
    }

    public override DayVisits Evolve(DayVisits? snapshot, DateOnly id, IEvent e)
    {
        snapshot ??= new DayVisits();
        snapshot.Count++;
        return snapshot;
    }
}

/// <summary>
/// marten#6518 / jasperfx#1570: what the shared <c>RebuildByIdentityFromTagCompliance</c> can't see of Marten's rebuild
/// by identity over tag values: both tag storages side by side, every kind of value, strong-typed identities, one event
/// under two tag types, dates stored as infinity, unreadable events, and a filter on the stream's type.
/// </summary>
public class rebuilding_by_identity_from_tags: OneOffConfigurationsContext
{
    private static readonly TimeSpan Generous = 60.Seconds();
    private static readonly DateOnly Monday = new(2026, 12, 28);
    private static readonly DateOnly Tuesday = Monday.AddDays(1);

    private void configure(DcbStorageMode mode, Action<StoreOptions> configure)
        => StoreOptions(opts =>
        {
            opts.Events.DcbStorageMode = mode;
            opts.Projections.DefaultRebuildStrategy = RebuildStrategy.ByIdentity;
            opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Pause;
            opts.Projections.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
            opts.Events.AddEventType<Visited>();
            configure(opts);
            opts.Projections.SlowPollingTime = 100.Milliseconds();
            opts.Projections.FastPollingTime = 50.Milliseconds();
        });

    private IEventDatabase theDatabase => (MartenDatabase)theStore.Storage.Database;

    private IRebuildByIdentitySource theSource => ((IEventStore)theStore).RebuildByIdentitySourceFor(theDatabase);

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

    // An event in a stream of its own, with these tags
    private async Task<Guid> visitAsync(Visited visited, params object[] tags)
    {
        await using var session = theStore.LightweightSession();
        var @event = session.Events.BuildEvent(visited);
        if (tags.Length > 0) @event.WithTag(tags);
        var stream = session.Events.StartStream(Guid.NewGuid(), @event).Id;
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return stream;
    }

    private async Task executeSqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = conn.CreateCommand();
        command.CommandText = sql.Replace("{schema}", SchemaName);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private async Task<RebuildByIdentityRequest> aRequestAsync(Type identityType, params Type[] tagTypes)
        => new(theShard, await theDatabase.FetchHighestEventSequenceNumber(TestContext.Current.CancellationToken),
            new IdentityAccess(IdentityAccessClass.Tag, "Every identity is a tag value"))
        {
            IdentityType = identityType,
            TagTypes = tagTypes,
            IncludeEventTags = true,
            EventTypes = [typeof(Visited)]
        };

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public Task guids(DcbStorageMode mode)
        => rebuildAndCompareAsync<GuidVisits, VisitGuidTag, Guid>(mode, x => new VisitGuidTag(x),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public Task strings(DcbStorageMode mode)
        => rebuildAndCompareAsync<TextVisits, VisitTextTag, string>(mode, x => new VisitTextTag(x),
            "o'hare \"T3\", gate => 7", "ohare", "OHARE");

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public Task ints(DcbStorageMode mode)
        => rebuildAndCompareAsync<NumberVisits, VisitNumberTag, int>(mode, x => new VisitNumberTag(x), -7, 7, 1234567);

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public Task longs(DcbStorageMode mode)
        => rebuildAndCompareAsync<BigNumberVisits, VisitBigNumberTag, long>(mode, x => new VisitBigNumberTag(x),
            long.MinValue, 7, long.MaxValue);

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public Task dates(DcbStorageMode mode)
        => rebuildAndCompareAsync<DayVisits, VisitDayTag, DateOnly>(mode, x => new VisitDayTag(x),
            Monday, Tuesday, DateOnly.MaxValue);

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public Task strong_typed_identities(DcbStorageMode mode)
        => rebuildAndCompareAsync<SuiteVisits, VisitSuiteId, VisitSuiteId>(mode, x => x,
            new VisitSuiteId(Guid.NewGuid()), new VisitSuiteId(Guid.NewGuid()), new VisitSuiteId(Guid.NewGuid()));

    // The oldest value has one event, the next two, and so on
    private async Task rebuildAndCompareAsync<TDoc, TTag, TId>(DcbStorageMode mode, Func<TId, TTag> tagFor,
        params TId[] values) where TDoc : Visits<TId>, new() where TTag : notnull where TId : notnull
    {
        configure(mode, opts =>
        {
            opts.Events.RegisterTagType<TTag>("visit");
            opts.Projections.Add(new VisitsProjection<TDoc, TTag, TId>(), ProjectionLifecycle.Async,
                asyncConfiguration: x => x.RebuildByIdentityPageSize = 2);
        });

        for (var i = 0; i < values.Length; i++)
        {
            for (var j = 0; j <= i; j++) await visitAsync(new Visited(), tagFor(values[i]));
        }

        // Nobody's
        await visitAsync(new Visited());

        using var daemon = await aCaughtUpDaemonAsync();

        async Task<Dictionary<TId, int>> countsAsync()
        {
            await using var query = theStore.QuerySession();
            return (await query.Query<TDoc>().ToListAsync(TestContext.Current.CancellationToken))
                .ToDictionary(x => x.Id, x => x.Count);
        }

        var before = await countsAsync();
        before.ShouldBe(values.Select((x, i) => (x, i)).ToDictionary(x => x.x, x => x.i + 1), ignoreOrder: true);

        await using (var session = theStore.LightweightSession())
        {
            foreach (var value in values) session.Store(new TDoc { Id = value, Count = 999 });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);

        (await countsAsync()).ShouldBe(before, ignoreOrder: true);
        var status = (await statusAsync()).ShouldNotBeNull("the projection was rebuilt by sequence");
        (status.State, status.Total, status.Completed)
            .ShouldBe((RebuildByIdentityState.Completed, values.Length, values.Length));

        // The tickets are the values' own text, newest first
        var plan = (await theSource.PrepareAsync(await aRequestAsync(typeof(TId), typeof(TTag)),
            TestContext.Current.CancellationToken)).Single();
        (await theSource.NextIdentitiesAsync(plan, null, 10, TestContext.Current.CancellationToken))
            .Select(x => x.Identity).ShouldBe(values.Reverse().Select(x => ParkedIdentityText.Format(x)));
        await theSource.AbandonAsync(theShard, TestContext.Current.CancellationToken);
    }

    // The one way to give an event two values in hstore mode, and it can be the same value twice
    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task an_event_under_two_tag_types_is_read_once_and_is_in_each_identity_once(DcbStorageMode mode)
    {
        configure(mode, opts =>
        {
            opts.Events.RegisterTagType<VisitDayTag>("visit_day");
            opts.Events.RegisterTagType<VisitDayAliasTag>("visit_day_alias");
            opts.Projections.RebuildErrors.SkipSerializationErrors = true;
            opts.Projections.Add(new DayVisitsByEitherTagProjection(), ProjectionLifecycle.Async);
        });

        await visitAsync(new Visited(), new VisitDayTag(Monday));
        await visitAsync(new Visited(), new VisitDayTag(Monday), new VisitDayAliasTag(Monday));
        await visitAsync(new Visited(), new VisitDayTag(Monday), new VisitDayAliasTag(Tuesday));
        var damaged = await visitAsync(new Visited(), new VisitDayTag(Tuesday), new VisitDayAliasTag(Monday));

        using var daemon = await aCaughtUpDaemonAsync();
        await executeSqlAsync(
            $"update {{schema}}.mt_events set data = '\"unreadable\"'::jsonb where stream_id = '{damaged}'");

        await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);

        await using (var query = theStore.QuerySession())
        {
            (await query.LoadAsync<DayVisits>(Monday, TestContext.Current.CancellationToken)).ShouldNotBeNull()
                .Count.ShouldBe(3);
            (await query.LoadAsync<DayVisits>(Tuesday, TestContext.Current.CancellationToken)).ShouldNotBeNull()
                .Count.ShouldBe(1);
        }

        var status = (await statusAsync()).ShouldNotBeNull();
        (status.State, status.Total, status.Completed).ShouldBe((RebuildByIdentityState.Completed, 2, 2));

        // What the source hands the daemon for it
        var request = await aRequestAsync(typeof(DateOnly), typeof(VisitDayTag), typeof(VisitDayAliasTag)) with
        {
            ErrorHandling = theStore.Options.Projections.RebuildErrors
        };
        var plan = (await theSource.PrepareAsync(request, TestContext.Current.CancellationToken)).Single();
        var page = await theSource.NextIdentitiesAsync(plan, null, 10, TestContext.Current.CancellationToken);
        var loaded = await theSource.LoadEventsAsync(plan, page, TestContext.Current.CancellationToken);
        var monday = loaded.Single(x => x.Ticket.Identity == "2026-12-28");
        var tuesday = loaded.Single(x => x.Ticket.Identity == "2026-12-29");

        monday.Events.Select(x => x.Sequence).ShouldBe([1, 2, 3]);
        monday.Events[1].Tags.ShouldNotBeNull().Count.ShouldBe(2);
        tuesday.Events.ShouldHaveSingleItem().ShouldBeSameAs(monday.Events[2]);

        // An event nobody can read is reported for each of its identities
        monday.Unreadable.ShouldHaveSingleItem().Sequence.ShouldBe(4);
        tuesday.Unreadable.ShouldHaveSingleItem().ShouldBeSameAs(monday.Unreadable[0]);

        await theSource.AbandonAsync(theShard, TestContext.Current.CancellationToken);
    }

    // #6488: how a rich append stored the last day before it bound a date as its text. The first day is stored the
    // same way, and is DateOnly's default, which no projection makes a document for.
    [Fact]
    public async Task a_day_stored_as_infinity_is_the_same_identity_as_the_day()
    {
        configure(DcbStorageMode.TagTables, opts =>
        {
            opts.Events.RegisterTagType<VisitDayTag>("visit_day");
            opts.Projections.Add(new VisitsProjection<DayVisits, VisitDayTag, DateOnly>(), ProjectionLifecycle.Async);
        });

        await visitAsync(new Visited(), new VisitDayTag(DateOnly.MaxValue));
        await visitAsync(new Visited(), new VisitDayTag(DateOnly.MaxValue));
        await visitAsync(new Visited(), new VisitDayTag(DateOnly.MinValue));
        await executeSqlAsync("update {schema}.mt_event_tag_visit_day set value = 'infinity' where seq_id = 1");
        await executeSqlAsync("update {schema}.mt_event_tag_visit_day set value = '-infinity' where seq_id = 3");

        using var daemon = await aCaughtUpDaemonAsync();
        await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);

        (await statusAsync()).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Completed);
        await using var query = theStore.QuerySession();
        (await query.Query<DayVisits>().ToListAsync(TestContext.Current.CancellationToken)).ShouldHaveSingleItem()
            .ShouldSatisfyAllConditions(x => x.Id.ShouldBe(DateOnly.MaxValue), x => x.Count.ShouldBe(2));
    }

    // The projection's own filter on the stream's aggregate type, which the daemon's loader applies too
    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task only_events_of_the_projections_stream_type(DcbStorageMode mode)
    {
        configure(mode, opts =>
        {
            opts.Events.RegisterTagType<VisitNumberTag>("visit");
            var projection = new VisitsProjection<NumberVisits, VisitNumberTag, int>();
            projection.FilterIncomingEventsOnStreamType(typeof(TextVisits));
            opts.Projections.Add(projection, ProjectionLifecycle.Async);
        });

        await using (var session = theStore.LightweightSession())
        {
            foreach (var (number, isText) in new[] { (1, true), (1, false), (2, false) })
            {
                var @event = session.Events.BuildEvent(new Visited());
                @event.WithTag(new VisitNumberTag(number));
                if (isText) session.Events.StartStream<TextVisits>(Guid.NewGuid(), @event);
                else session.Events.StartStream<GuidVisits>(Guid.NewGuid(), @event);
            }

            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await aCaughtUpDaemonAsync();
        await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);

        (await statusAsync()).ShouldNotBeNull().Total.ShouldBe(1);
        await using var query = theStore.QuerySession();
        (await query.LoadAsync<NumberVisits>(1, TestContext.Current.CancellationToken)).ShouldNotBeNull()
            .Count.ShouldBe(1);
        (await query.LoadAsync<NumberVisits>(2, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    // The same when only one identity is rebuilt. It used to be folded with the events the projection never saw
    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task one_identity_is_rebuilt_from_the_projections_stream_type_only(DcbStorageMode mode)
    {
        configure(mode, opts =>
        {
            opts.Events.RegisterTagType<VisitNumberTag>("visit");
            var projection = new VisitsProjection<NumberVisits, VisitNumberTag, int>();
            projection.FilterIncomingEventsOnStreamType(typeof(TextVisits));
            opts.Projections.Add(projection, ProjectionLifecycle.Async);
        });

        await using (var session = theStore.LightweightSession())
        {
            foreach (var isText in new[] { true, false })
            {
                var @event = session.Events.BuildEvent(new Visited());
                @event.WithTag(new VisitNumberTag(1));
                if (isText) session.Events.StartStream<TextVisits>(Guid.NewGuid(), @event);
                else session.Events.StartStream<GuidVisits>(Guid.NewGuid(), @event);
            }

            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await aCaughtUpDaemonAsync();
        (await countAsync()).ShouldBe(1);

        await daemon.RebuildIdentityAsync(theShard.Name, null, 1, TestContext.Current.CancellationToken);
        await daemon.StopAllAsync();

        (await countAsync()).ShouldBe(1);

        async Task<int> countAsync()
        {
            await using var query = theStore.QuerySession();
            return (await query.LoadAsync<NumberVisits>(1, TestContext.Current.CancellationToken)).ShouldNotBeNull()
                .Count;
        }
    }

    // A date as a parked identity: written, read back, and its events found by the tag again
    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task a_date_is_parked_by_the_rebuild_and_replayed(DcbStorageMode mode)
    {
        configure(mode, opts =>
        {
            opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Park;
            opts.Events.RegisterTagType<VisitDayTag>("visit_day");
            opts.Projections.Add(new VisitsProjection<DayVisits, VisitDayTag, DateOnly>(), ProjectionLifecycle.Async);
        });

        await visitAsync(new Visited(), new VisitDayTag(Monday));
        await visitAsync(new Visited(), new VisitDayTag(Tuesday));
        await visitAsync(new Visited(true), new VisitDayTag(Tuesday));

        using var daemon = await aCaughtUpDaemonAsync();

        VisitsProjection<DayVisits, VisitDayTag, DateOnly>.IsBroken = true;
        try
        {
            await daemon.RebuildProjectionAsync(theShard.Name, Generous, TestContext.Current.CancellationToken);
        }
        finally
        {
            VisitsProjection<DayVisits, VisitDayTag, DateOnly>.IsBroken = false;
        }

        var status = (await statusAsync()).ShouldNotBeNull();
        (status.State, status.Completed, status.Failed).ShouldBe((RebuildByIdentityState.Completed, 1, 1));

        var parked = (await theDatabase.FetchParkedIdentitiesAsync(
            new ParkedIdentityQuery { ProjectionName = theShard.Name }, TestContext.Current.CancellationToken)).Single();
        (parked.IdentityType, parked.IdentityText).ShouldBe(("date", "2026-12-29"));
        parked.Identity.ShouldBe(Tuesday);

        await daemon.StartAgentAsync(theShard, TestContext.Current.CancellationToken);
        await theStore.WaitForNonStaleProjectionDataAsync(Generous);
        await daemon.ReplayParkedIdentityAsync(theShard.Name, null, parked.Identity, TestContext.Current.CancellationToken);

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<DayVisits>(Tuesday, TestContext.Current.CancellationToken)).ShouldNotBeNull()
            .Count.ShouldBe(2);
    }

    // The sample in docs/events/projections/rebuilding-by-identity.md
    [Fact]
    public async Task a_projection_grouped_by_a_tag_asks_for_it_in_its_own_options()
    {
        base.StoreOptions(opts =>
        {
            opts.Events.RegisterTagType<BillingAccountId>("billing_account");
            opts.Events.TagWith<ChargePosted>(e => new BillingAccountId(e.Account));
            opts.Events.TagWith<PaymentReceived>(e => new BillingAccountId(e.Account));
            opts.Projections.Add<AccountStatementProjection>(ProjectionLifecycle.Async);
        });

        var checking = Guid.NewGuid();
        var savings = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new PaymentReceived(checking, 100m));
            session.Events.StartStream(Guid.NewGuid(), new ChargePosted(checking, 30m));

            // One event of two accounts, which tag tables can hold and hstore can't
            var fee = session.Events.BuildEvent(new FeeCharged(5m));
            fee.WithTag(new BillingAccountId(checking), new BillingAccountId(savings));
            session.Events.StartStream(Guid.NewGuid(), fee);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await aCaughtUpDaemonAsync();
        await daemon.RebuildProjectionAsync("AccountStatement", Generous, TestContext.Current.CancellationToken);

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<AccountStatement>(checking, TestContext.Current.CancellationToken)).ShouldNotBeNull()
            .Balance.ShouldBe(65m);
        (await query.LoadAsync<AccountStatement>(savings, TestContext.Current.CancellationToken)).ShouldNotBeNull()
            .Balance.ShouldBe(-5m);
        (await statusAsync()).ShouldNotBeNull().Total.ShouldBe(2);
    }
}
