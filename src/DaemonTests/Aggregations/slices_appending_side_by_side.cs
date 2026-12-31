using System;
using System.Linq;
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

/// <summary>Every slice appends to the same stream, and the slices run side by side.</summary>
public partial class LampCounter: SingleStreamProjection<Lamp, Guid>
{
    public static Guid Target;

    public override Lamp? Evolve(Lamp? snapshot, Guid id, IEvent e)
        => e.Data is LampLit lit ? new Lamp { Id = id, Name = lit.Name } : snapshot;

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<Lamp> slice)
    {
        operations.Events.Append(Target, new LampSeen("counted"));
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The slices of a page run side by side, and each appends to the same stream through <c>operations.Events</c>.
/// </summary>
public class slices_appending_side_by_side: OneOffConfigurationsContext
{
    [Theory]
    [InlineData(EventAppendMode.Rich)]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task slices_side_by_side_append_to_one_stream(EventAppendMode mode)
    {
        var target = Guid.NewGuid();
        LampCounter.Target = target;
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Events.AddEventType<LampSeen>();
            opts.Projections.Add(new LampCounter(), ProjectionLifecycle.Async);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(target, new LampDusted());

            // All of them in one page
            for (var i = 0; i < 300; i++) session.Events.Append(Guid.NewGuid(), new LampLit("Aladdin"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(20.Seconds());

        await using var query = theStore.LightweightSession();
        var events = await query.Events.FetchStreamAsync(target, token: TestContext.Current.CancellationToken);
        events.Count.ShouldBe(301);
        events.Select(x => x.Version).ShouldBe(Enumerable.Range(1, 301).Select(i => (long)i));
    }
}
