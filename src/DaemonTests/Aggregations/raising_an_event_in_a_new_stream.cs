using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.Aggregations;

public record KettleFilled(int Liters);

public record KettleBroken;

/// <summary>The projection doesn't take this one.</summary>
public record KettlePolished;

public record KettleReady;

public class Kettle
{
    public Guid Id { get; set; }
    public int Liters { get; set; }
}

public partial class KettleProjection: SingleStreamProjection<Kettle, Guid>
{
    public void Apply(KettleFilled e, Kettle kettle) => kettle.Liters += e.Liters;

    public void Apply(KettleBroken _, Kettle kettle) => throw new InvalidOperationException("broken");

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<Kettle> slice)
    {
        if (slice.Events().Any(x => x.Data is KettleFilled)) slice.AppendEvent(new KettleReady());
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// A projection raises an event in the stream whose first event is in the page. The page doesn't always hold all events of
/// that stream.
/// </summary>
public class raising_an_event_in_a_new_stream: OneOffConfigurationsContext
{
    private readonly Guid _kettle = Guid.NewGuid();

    private async Task appendAsync(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(_kettle, events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("whole stream")]
    [InlineData("an event it doesn't take")]
    [InlineData("a skipped event")]
    [InlineData("an event after the page")]
    public async Task the_event_goes_behind_what_is_there(string what)
    {
        StoreOptions(opts =>
        {
            opts.Events.AddEventType<KettlePolished>();
            opts.Projections.Add<KettleProjection>(ProjectionLifecycle.Async,
                asyncConfiguration: x => x.BatchSize = what == "an event after the page" ? 1 : 100);
            opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
        });

        // The daemon runs, so the page is not replayed without side effects
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        object[] events = what switch
        {
            "an event it doesn't take" => [new KettleFilled(1), new KettlePolished()],
            "a skipped event" => [new KettleFilled(1), new KettleBroken()],
            "an event after the page" => [new KettleFilled(1), new KettleFilled(2)],
            _ => [new KettleFilled(1)]
        };
        await appendAsync(events);

        await daemon.WaitForNonStaleData(20.Seconds());

        await using var query = theStore.QuerySession();
        var stream = await query.Events.FetchStreamAsync(_kettle, token: TestContext.Current.CancellationToken);
        stream.Take(events.Length).Select(x => x.Data).ShouldBe(events);
        stream.Skip(events.Length).ShouldAllBe(x => x.Data is KettleReady);
        stream.Count.ShouldBeGreaterThan(events.Length);
        stream.Select(x => x.Version).ShouldBe(Enumerable.Range(1, stream.Count).Select(x => (long)x));

        // And the shard goes on
        var other = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(other, new KettleFilled(5));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await daemon.WaitForNonStaleData(20.Seconds());
        (await query.LoadAsync<Kettle>(other, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }
}
