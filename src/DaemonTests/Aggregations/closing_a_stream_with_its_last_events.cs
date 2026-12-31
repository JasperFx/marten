using System;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.Aggregations;

public record StallOpened(string Name);

public class Stall
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public void Apply(StallOpened e) => Name = e.Name;
}

public class StallSign
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public partial class StallSignProjection: SingleStreamProjection<StallSign, Guid>
{
    public void Apply(StallOpened e, StallSign sign) => sign.Name = e.Name;
}

/// <summary>
/// The docs say to close a stream together with its last events by appending an Archived event (marten#6556).
/// </summary>
public class closing_a_stream_with_its_last_events: OneOffConfigurationsContext
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_new_stream_is_archived_by_the_projection_that_owns_it(bool includeArchivedEvents)
    {
        var token = TestContext.Current.CancellationToken;
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<Stall>(SnapshotLifecycle.Async);
            opts.Projections.Add(new StallSignProjection { IncludeArchivedEvents = includeArchivedEvents },
                ProjectionLifecycle.Async);
        });

        var stall = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<Stall>(stall, new StallOpened("Lamps"), new Archived("Sold out"));
            await session.SaveChangesAsync(token);
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAgentAsync("Stall:All", token);
        await daemon.Tracker.WaitForShardState("Stall:All", 2, 20.Seconds());

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Stall>(stall, token)).ShouldNotBeNull().Name.ShouldBe("Lamps");
        (await query.Events.FetchStreamStateAsync(stall, token)).ShouldNotBeNull().IsArchived.ShouldBeTrue();

        // This one gets to the events after the other one archived them
        await daemon.StartAgentAsync("StallSign:All", token);
        await daemon.WaitForNonStaleData(20.Seconds());
        (await query.LoadAsync<StallSign>(stall, token) != null).ShouldBe(includeArchivedEvents);
    }
}
