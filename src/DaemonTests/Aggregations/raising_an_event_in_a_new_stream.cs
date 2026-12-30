using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Archiving;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.Aggregations;

public record KettleFilled(int Liters);

public record KettleBroken;

/// <summary>The projection doesn't take this one.</summary>
public record KettlePolished;

public record KettleReady;

public record KettlePosition(long Version, long Sequence);

public interface IKettle
{
    int Liters { get; set; }

    /// <summary>The raised events as the projection got them afterwards</summary>
    List<KettlePosition> Ready { get; }
}

public class Kettle: IKettle
{
    public Guid Id { get; set; }
    public int Liters { get; set; }
    public List<KettlePosition> Ready { get; set; } = [];
}

public class NamedKettle: IKettle
{
    public string Id { get; set; } = "";
    public int Liters { get; set; }
    public List<KettlePosition> Ready { get; set; } = [];
}

public abstract class KettleProjectionBase<TDoc, TId>: SingleStreamProjection<TDoc, TId>
    where TDoc : class, IKettle, new() where TId : notnull
{
    protected KettleProjectionBase()
    {
        IncludeType<KettleFilled>();
        IncludeType<KettleBroken>();
        IncludeType<KettleReady>();
        IncludeType<Archived>();
    }

    public override TDoc? Evolve(TDoc? snapshot, TId id, IEvent e)
    {
        switch (e.Data)
        {
            case KettleFilled filled:
                snapshot ??= new TDoc();
                snapshot.Liters += filled.Liters;
                break;
            case KettleReady:
                snapshot ??= new TDoc();
                snapshot.Ready.Add(new KettlePosition(e.Version, e.Sequence));
                break;
            case KettleBroken:
                throw new InvalidOperationException("broken");
        }

        return snapshot;
    }

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<TDoc> slice)
    {
        if (slice.Events().Any(x => x.Data is KettleFilled)) slice.AppendEvent(new KettleReady());
        return ValueTask.CompletedTask;
    }
}

public partial class KettleProjection: KettleProjectionBase<Kettle, Guid>;

public partial class NamedKettleProjection: KettleProjectionBase<NamedKettle, string>;

/// <summary>
/// marten#6549: a projection raises an event in the stream whose first event is in the page. The page doesn't always hold
/// all events of that stream. Nor does it always start the stream.
/// </summary>
public class raising_an_event_in_a_new_stream: OneOffConfigurationsContext
{
    private const string Tenant = "tea";
    private string _tenant = StorageConstants.DefaultTenantId;

    public static TheoryData<string, EventAppendMode, StreamIdentity, bool> Pages()
    {
        var data = new TheoryData<string, EventAppendMode, StreamIdentity, bool>();
        foreach (var what in new[]
                 {
                     "whole stream", "an event it doesn't take", "a skipped event", "an event after the page",
                     "an older stream"
                 })
        foreach (var mode in Enum.GetValues<EventAppendMode>())
        foreach (var identity in Enum.GetValues<StreamIdentity>())
        {
            data.Add(what, mode, identity, false);

            // Tenant partitions need a quick mode
            if (mode != EventAppendMode.Rich) data.Add(what, mode, identity, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task the_event_goes_behind_what_is_there(string what, EventAppendMode mode, StreamIdentity identity,
        bool tenantPartitions)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Events.StreamIdentity = identity;
            opts.Events.AddEventType<KettlePolished>();
            if (tenantPartitions)
            {
                opts.Events.TenancyStyle = TenancyStyle.Conjoined;
                opts.Events.UseTenantPartitionedEvents = true;
                opts.Policies.AllDocumentsAreMultiTenanted();
            }

            void configure(AsyncOptions x) => x.BatchSize = what == "an event after the page" ? 1 : 100;
            if (identity == StreamIdentity.AsGuid)
                opts.Projections.Add<KettleProjection>(ProjectionLifecycle.Async, asyncConfiguration: configure);
            else
                opts.Projections.Add<NamedKettleProjection>(ProjectionLifecycle.Async, asyncConfiguration: configure);
            opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
        });

        if (tenantPartitions)
        {
            _tenant = Tenant;
            await theStore.Advanced.AddMartenManagedTenantsAsync(TestContext.Current.CancellationToken, Tenant);
        }

        // The daemon runs, so the page is not replayed without side effects
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        var kettle = Guid.NewGuid();
        object[] events = what switch
        {
            "an event it doesn't take" => [new KettleFilled(1), new KettlePolished()],
            "a skipped event" => [new KettleFilled(1), new KettleBroken()],
            "an event after the page" => [new KettleFilled(1), new KettleFilled(2)],
            _ => [new KettleFilled(1)]
        };

        if (what == "an older stream")
        {
            await appendAsync(kettle, new KettlePolished());
            await daemon.WaitForNonStaleData(20.Seconds());
        }

        await appendAsync(kettle, events);
        if (what == "an older stream") events = [new KettlePolished(), .. events];

        var raised = events.Count(x => x is KettleFilled);
        var stream = await streamOf(kettle, events.Length + raised, daemon);
        stream.Take(events.Length).Select(x => x.Data).ShouldBe(events);
        stream.Skip(events.Length).ShouldAllBe(x => x.Data is KettleReady);
        stream.Count.ShouldBe(events.Length + raised);
        stream.Select(x => x.Version).ShouldBe(Enumerable.Range(1, stream.Count).Select(x => (long)x));
        stream.Select(x => x.Sequence).ShouldBeInOrder(SortDirection.Ascending);
        stream.Select(x => x.Sequence).Distinct().Count().ShouldBe(stream.Count);

        // The projection gets the raised event with the same numbers
        var document = await documentOf(kettle);
        document.ShouldNotBeNull().Ready.ShouldBe(stream.Where(x => x.Data is KettleReady)
            .Select(x => new KettlePosition(x.Version, x.Sequence)));

        // And the shard goes on
        var other = Guid.NewGuid();
        await appendAsync(other, new KettleFilled(5));
        (await streamOf(other, 2, daemon)).Count.ShouldBe(2);
        (await documentOf(other)).ShouldNotBeNull().Ready.Count.ShouldBe(1);
    }

    /// <summary>
    /// marten#6554
    /// </summary>
    [Theory]
    [InlineData(StreamIdentity.AsGuid)]
    [InlineData(StreamIdentity.AsString)]
    public async Task in_an_older_stream_that_the_page_archives(StreamIdentity identity)
    {
        StoreOptions(opts =>
        {
            opts.Events.StreamIdentity = identity;
            if (identity == StreamIdentity.AsGuid) opts.Projections.Add<KettleProjection>(ProjectionLifecycle.Async);
            else opts.Projections.Add<NamedKettleProjection>(ProjectionLifecycle.Async);
        });
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        var kettle = Guid.NewGuid();
        await appendAsync(kettle, new KettleFilled(1));
        (await streamOf(kettle, 2, daemon)).Count.ShouldBe(2);
        await appendAsync(kettle, new KettleFilled(2), new Archived("empty"));
        await daemon.WaitForNonStaleData(20.Seconds());

        await using var query = theStore.QuerySession();
        var events = await query.Events.QueryAllRawEvents().Where(x => x.MaybeArchived()).OrderBy(x => x.Sequence)
            .ToListAsync(TestContext.Current.CancellationToken);
        events.Select(x => x.Data.GetType()).ShouldBe([
            typeof(KettleFilled), typeof(KettleReady), typeof(KettleFilled), typeof(Archived), typeof(KettleReady)
        ]);
        events.Select(x => x.Version).ShouldBe([1L, 2L, 3L, 4L, 5L]);
    }

    private bool byGuid => theStore.Options.Events.StreamIdentity == StreamIdentity.AsGuid;

    private async Task appendAsync(Guid id, params object[] events)
    {
        await using var session = theStore.LightweightSession(_tenant);
        if (byGuid) session.Events.Append(id, events);
        else session.Events.Append(id.ToString(), events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    // Raised events move the high water mark once more, after the daemon has caught up with what was appended
    private async Task<IReadOnlyList<IEvent>> streamOf(Guid id, int count, IProjectionDaemon daemon)
    {
        IReadOnlyList<IEvent> stream = [];
        for (var i = 0; i < 40 && stream.Count < count; i++)
        {
            await daemon.WaitForNonStaleData(20.Seconds());
            await using var query = theStore.QuerySession(_tenant);
            stream = byGuid
                ? await query.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken)
                : await query.Events.FetchStreamAsync(id.ToString(), token: TestContext.Current.CancellationToken);
            if (stream.Count < count) await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        await daemon.WaitForNonStaleData(20.Seconds());
        return stream;
    }

    private async Task<IKettle?> documentOf(Guid id)
    {
        await using var query = theStore.QuerySession(_tenant);
        return byGuid
            ? await query.LoadAsync<Kettle>(id, TestContext.Current.CancellationToken)
            : await query.LoadAsync<NamedKettle>(id.ToString(), TestContext.Current.CancellationToken);
    }
}
