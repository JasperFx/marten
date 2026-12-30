using System;
using System.Linq;
using System.Threading.Tasks;
using DaemonTests.Internals;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace DaemonTests.ProjectionDefinitions;

public class DefTripByName
{
    public string Id { get; set; } = string.Empty;
    public int Trips { get; set; }
}

public class DefTripByNameProjection: MultiStreamProjection<DefTripByName, string>
{
    public DefTripByNameProjection()
    {
        Name = "TripsByName";
        Identity<DefTripStarted>(x => x.Name);
    }

    public void Apply(DefTripStarted e, DefTripByName trips) => trips.Trips++;
}

/// <summary>
/// jasperfx#1575: what happens to the documents when a projection goes from inline to async, and that the change is
/// reported with the option it takes.
/// </summary>
public class from_inline_to_async: DefinitionTestContext
{
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task an_async_projection_without_progress_starts_at_the_first_event(bool asInline, int trips)
    {
        var inline = StoreOptions(opts =>
        {
            opts.Projections.Add(new DefTripByNameProjection(), ProjectionLifecycle.Inline);
            opts.Projections.TrackDefinitions(ProjectionDefinitionTracking.Warn);
        });
        await AppendTripAsync(inline, new DefTripStarted("One"));

        var logger = new RecordingLogger();
        var async = SeparateStore(opts =>
        {
            opts.DotNetLogger = logger;
            var projection = new DefTripByNameProjection();
            if (asInline) projection.Options.SubscribeAsInlineToAsync();
            opts.Projections.Add(projection, ProjectionLifecycle.Async);
            opts.Projections.TrackDefinitions(ProjectionDefinitionTracking.Warn);
        });
        await RunNodeAsync(async);

        await using var session = async.QuerySession();
        (await session.LoadAsync<DefTripByName>("One", Token))!.Trips.ShouldBe(trips);

        logger.Entries.Single(x => x.Level == LogLevel.Warning && x.Message.Contains("definition")).Message
            .ShouldContain("SubscribeAsInlineToAsync()");
    }
}
