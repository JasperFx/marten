using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.Resiliency;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Dcb;
using Marten.Events.Projections;
using Marten.Storage;
using Marten.Subscriptions;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.Aggregations;

/// <summary>Writes through <c>operations.Events</c> in its own code, for every lamp that is lit.</summary>
public partial class LampWriter: EventProjection
{
    private readonly Action<IEvent<LampLit>, IDocumentOperations> _write;

    public LampWriter(Action<IEvent<LampLit>, IDocumentOperations> write)
    {
        _write = write;
    }

    public void Project(IEvent<LampLit> e, IDocumentOperations operations) => _write(e, operations);
}

public class LampWritingSubscription(Action<IEvent<LampLit>, IDocumentOperations> write): SubscriptionBase
{
    public override Task<IChangeListener> ProcessEventsAsync(EventRange page, ISubscriptionController controller,
        IDocumentOperations operations, CancellationToken cancellationToken)
    {
        foreach (var e in page.Events.OfType<IEvent<LampLit>>()) write(e, operations);
        return Task.FromResult(NullChangeListener.Instance);
    }
}

/// <summary>
/// marten#6557 and marten#6558: a projection or a subscription that appends through <c>operations.Events</c> in its own code,
/// rather than through side effects. Before, <c>StartStream</c> stored the stream's row and none of its events, and a tagged
/// event stopped the shard with a NullReferenceException.
/// </summary>
public class appending_from_projection_code: OneOffConfigurationsContext
{
    public static readonly MatrixTheoryData<EventAppendMode, int> ModesAndCounts = new(
        [EventAppendMode.Rich, EventAppendMode.Quick, EventAppendMode.QuickWithServerTimestamps], [1, 3]);

    public static readonly MatrixTheoryData<EventAppendMode, bool> ModesAndTags = new(
        [EventAppendMode.Rich, EventAppendMode.Quick, EventAppendMode.QuickWithServerTimestamps], [false, true]);

    public static readonly TheoryData<EventAppendMode> Modes = new(
        EventAppendMode.Rich, EventAppendMode.Quick, EventAppendMode.QuickWithServerTimestamps);

    private readonly Guid _target = Guid.NewGuid();
    private readonly LampTag _tag = new(Guid.NewGuid().ToString());
    private string _tenant = StorageConstants.DefaultTenantId;
    private IProjectionDaemon? _daemon;

    public override async ValueTask DisposeAsync()
    {
        FlakyBatchFaults.Forget(_target);
        _daemon?.Dispose();
        await base.DisposeAsync();
    }

    private LampSeen[] seen(int count) => Enumerable.Range(1, count).Select(i => new LampSeen($"seen {i}")).ToArray();

    private object[] tagged(IDocumentOperations operations, int count)
        => seen(count).Select(x => (object)operations.Events.BuildEvent(x).WithTag(_tag)).ToArray();

    private async Task startAsync(EventAppendMode mode, Action<IEvent<LampLit>, IDocumentOperations> write,
        bool subscription = false, Action<StoreOptions>? configure = null, bool tagTypes = true)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Events.AddEventType<LampLit>();
            opts.Events.AddEventType<LampSeen>();
            opts.Events.AddEventType<LampDusted>();
            if (tagTypes) opts.Events.RegisterTagType<LampTag>("lamp");
            if (subscription) opts.Events.Subscribe(new LampWritingSubscription(write));
            else opts.Projections.Add(new LampWriter(write), ProjectionLifecycle.Async);
            configure?.Invoke(opts);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        if (theStore.Options.Events.UseTenantPartitionedEvents)
        {
            await theStore.Advanced.AddMartenManagedTenantsAsync(TestContext.Current.CancellationToken, _tenant);
        }

        _daemon = await theStore.BuildProjectionDaemonAsync();
        await _daemon.StartAllAsync();
    }

    private async Task appendAsync(Guid stream, params object[] events)
    {
        await using var session = theStore.LightweightSession(_tenant);
        session.Events.Append(stream, events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private Task lightALampAsync() => appendAsync(Guid.NewGuid(), new LampLit("Aladdin"));

    private Task catchUpAsync() => _daemon!.WaitForNonStaleData(20.Seconds());

    private async Task theTargetHoldsAsync(params string[] names)
    {
        await using var query = theStore.LightweightSession(_tenant);
        var events = await query.Events.FetchStreamAsync(_target, token: TestContext.Current.CancellationToken);
        events.Select(x => x.Data switch { LampSeen s => s.Name, LampDusted => "dusted", var d => d.GetType().Name })
            .ShouldBe(names);
        events.Select(x => x.Version).ShouldBe(Enumerable.Range(1, names.Length).Select(i => (long)i));

        var state = await query.Events.FetchStreamStateAsync(_target, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().Version.ShouldBe(names.Length);
    }

    private static string[] seenNames(int count) => Enumerable.Range(1, count).Select(i => $"seen {i}").ToArray();

    [Theory]
    [MemberData(nameof(ModesAndCounts))]
    public async Task a_projection_starts_a_stream(EventAppendMode mode, int count)
    {
        await startAsync(mode, (_, ops) => ops.Events.StartStream(_target, seen(count)));

        await lightALampAsync();
        await catchUpAsync();

        await theTargetHoldsAsync(seenNames(count));
    }

    [Theory]
    [MemberData(nameof(ModesAndCounts))]
    public async Task a_subscription_starts_a_stream(EventAppendMode mode, int count)
    {
        await startAsync(mode, (_, ops) => ops.Events.StartStream(_target, seen(count)), subscription: true);

        await lightALampAsync();
        await catchUpAsync();

        await theTargetHoldsAsync(seenNames(count));
    }

    [Theory]
    [MemberData(nameof(ModesAndTags))]
    public async Task a_projection_appends_to_a_stream_that_exists(EventAppendMode mode, bool withTags)
    {
        await startAsync(mode,
            (_, ops) => ops.Events.Append(_target, withTags ? tagged(ops, 3) : seen(3).Cast<object>().ToArray()));
        await appendAsync(_target, new LampDusted());

        await lightALampAsync();
        await catchUpAsync();

        await theTargetHoldsAsync(["dusted", .. seenNames(3)]);
        await theTagFindsAsync(withTags ? 3 : 0);
    }

    /// <summary>What worked before the fix, and has to stay as it was: an untagged append in a store without tag types</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public async Task an_untagged_append_in_a_store_without_tag_types(EventAppendMode mode)
    {
        await startAsync(mode, (_, ops) => ops.Events.Append(_target, seen(3).Cast<object>().ToArray()), tagTypes: false);
        await appendAsync(_target, new LampDusted());

        await lightALampAsync();
        await catchUpAsync();

        await theTargetHoldsAsync(["dusted", .. seenNames(3)]);
    }

    [Theory]
    [MemberData(nameof(ModesAndTags))]
    public async Task a_projection_starts_a_stream_with_tags(EventAppendMode mode, bool withTags)
    {
        await startAsync(mode,
            (_, ops) => ops.Events.StartStream(_target, withTags ? tagged(ops, 3) : seen(3).Cast<object>().ToArray()));

        await lightALampAsync();
        await catchUpAsync();

        await theTargetHoldsAsync(seenNames(3));
        await theTagFindsAsync(withTags ? 3 : 0);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task a_subscription_appends_tagged_events(EventAppendMode mode)
    {
        await startAsync(mode, (_, ops) => ops.Events.Append(_target, tagged(ops, 2)), subscription: true);
        await appendAsync(_target, new LampDusted());

        await lightALampAsync();
        await catchUpAsync();

        await theTargetHoldsAsync(["dusted", .. seenNames(2)]);
        await theTagFindsAsync(2);
    }

    private async Task theTagFindsAsync(int count)
    {
        await using var query = theStore.LightweightSession(_tenant);
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or<LampTag>(_tag), TestContext.Current.CancellationToken))
            .Count.ShouldBe(count);
    }

    /// <summary>#5062: an Append without events writes nothing, and doesn't create the stream</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public async Task an_append_without_events_writes_nothing(EventAppendMode mode)
    {
        await startAsync(mode, (_, ops) => ops.Events.Append(_target));

        await lightALampAsync();
        await catchUpAsync();

        await using var query = theStore.LightweightSession();
        (await query.Events.FetchStreamStateAsync(_target, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    /// <summary>
    /// A session refuses to start a stream that exists, and so does the page. The page is refused as a whole: none of the
    /// events are stored, and the shard doesn't get past the event.
    /// </summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public async Task starting_a_stream_twice_in_one_page_is_refused(EventAppendMode mode)
    {
        await startAsync(mode, (_, ops) =>
        {
            ops.Events.StartStream(_target, new LampSeen("first"));
            ops.Events.StartStream(_target, new LampSeen("second"));
        });

        await lightALampAsync();
        await theShardIsRefusedAsync();
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task starting_a_stream_that_exists_is_refused(EventAppendMode mode)
    {
        await startAsync(mode, (_, ops) => ops.Events.StartStream(_target, new LampSeen("first")));
        await appendAsync(_target, new LampDusted());

        await lightALampAsync();
        await theShardIsRefusedAsync("dusted");
    }

    private async Task theShardIsRefusedAsync(params string[] names)
    {
        var failure = await Should.ThrowAsync<Exception>(() => _daemon!.WaitForNonStaleData(5.Seconds()));

        // What the shard reports, for the issue
        await System.IO.File.AppendAllTextAsync(
            "/private/tmp/claude-501/s/641014026976/scratchpad/id1571_6557_refused.txt",
            $"{TestContext.Current.TestCase?.TestCaseDisplayName} | {describe(failure)}\n");

        if (names.Length == 0)
        {
            await using var query = theStore.LightweightSession(_tenant);
            (await query.Events.FetchStreamStateAsync(_target, TestContext.Current.CancellationToken)).ShouldBeNull();
        }
        else
        {
            await theTargetHoldsAsync(names);
        }
    }

    private static string describe(Exception e)
    {
        var all = e is AggregateException a ? a.Flatten().InnerExceptions.ToArray() : [e];
        return string.Join(" / ", all.Select(x => $"{x.GetType().Name}: {x.Message.Split('\n')[0]}"
                                                  + (x.InnerException is { } inner ? $" <- {inner.GetType().Name}: {inner.Message.Split('\n')[0]}" : "")));
    }

    /// <summary>A page that failed is built again from the start, and nothing of the first attempt is stored</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public async Task a_page_built_again_stores_the_events_once(EventAppendMode mode)
    {
        FlakyBatchFaults.Fail(_target, 2);
        await startAsync(mode, (_, ops) =>
        {
            ops.Events.StartStream(_target, seen(2));
            FlakyBatchFaults.Visit(_target);
        });

        await lightALampAsync();
        await catchUpAsync();

        FlakyBatchFaults.Attempts(_target).ShouldBe(3);
        await theTargetHoldsAsync(seenNames(2));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task a_projection_writes_for_a_tenant(bool partitions, bool start)
    {
        _tenant = "djinn";
        await startAsync(EventAppendMode.Quick, (_, ops) =>
        {
            if (start) ops.Events.StartStream(_target, tagged(ops, 2));
            else ops.Events.Append(_target, tagged(ops, 2));
        }, configure: opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.UseTenantPartitionedEvents = partitions;
            opts.Policies.AllDocumentsAreMultiTenanted();
        });
        if (!start) await appendAsync(_target, new LampDusted());

        await lightALampAsync();
        await catchUpAsync();

        string[] expected = start ? seenNames(2) : ["dusted", .. seenNames(2)];
        await theTargetHoldsAsync(expected);
        await theTagFindsAsync(2);

        await using (var other = theStore.LightweightSession())
        {
            (await other.Events.FetchStreamAsync(_target, token: TestContext.Current.CancellationToken)).ShouldBeEmpty();
        }

        // An ordinary append afterwards gets the next version and a sequence number of its own
        await appendAsync(_target, new LampSeen("afterwards"));
        await theTargetHoldsAsync([.. expected, "afterwards"]);
        await using var query = theStore.LightweightSession(_tenant);
        var sequences = (await query.Events.FetchStreamAsync(_target, token: TestContext.Current.CancellationToken))
            .Select(x => x.Sequence).ToArray();
        sequences.ShouldBeUnique();
        sequences.ShouldBe(sequences.Order());
    }

    /// <summary>The tags of an event that projection code appends count for a DCB boundary, as those of side effects do</summary>
    [Theory]
    [MemberData(nameof(ModesAndTags))]
    public async Task a_boundary_that_read_the_tag_is_refused(EventAppendMode mode, bool start)
    {
        await startAsync(mode, (_, ops) =>
        {
            if (start) ops.Events.StartStream(_target, tagged(ops, 1));
            else ops.Events.Append(_target, tagged(ops, 1));
        });
        if (!start) await appendAsync(_target, new LampDusted());

        // The tag has a version before the boundary reads it
        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(Guid.NewGuid(), session.Events.BuildEvent(new LampSeen("first")).WithTag(_tag));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await catchUpAsync();

        await using var deciding = theStore.LightweightSession();
        var boundary = await deciding.Events.FetchForWritingByTags<LampCount>(new EventTagQuery().Or<LampTag>(_tag),
            TestContext.Current.CancellationToken);
        boundary.Aggregate.ShouldNotBeNull().Seen.ShouldBe(1);

        await lightALampAsync();
        await catchUpAsync();
        await theTagFindsAsync(2);

        boundary.AppendOne(deciding.Events.BuildEvent(new LampSeen("decided")).WithTag(_tag));
        await Should.ThrowAsync<DcbConcurrencyException>(() => deciding.SaveChangesAsync(TestContext.Current.CancellationToken));
    }
}
