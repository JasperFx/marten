using System;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Projections;

/// <summary>
/// #6186: a new Version of an aggregate projection writes to a new, empty table, and Marten runs no projection
/// backfills (#5632). Started from the prior version's mark, it would build every document from the events after
/// the mark only, so that combination is refused when the store is built. Everything around it is left alone.
/// </summary>
public class refusing_subscribe_from_prior_version_mark
{
    private static InvalidProjectionException refused(Action<StoreOptions> configure) =>
        Should.Throw<InvalidProjectionException>(() => buildStore(configure));

    private static DocumentStore buildStore(Action<StoreOptions> configure) => DocumentStore.For(opts =>
    {
        opts.Connection(ConnectionSource.ConnectionString);
        configure(opts);
    });

    [Fact]
    public void a_version_bumped_single_stream_projection_is_refused()
    {
        var ex = refused(opts =>
            opts.Projections.Add(new PriorMarkTallyProjection(2, true), ProjectionLifecycle.Async));

        ex.Message.ShouldContain(typeof(PriorMarkTally).FullName!.Replace('+', '.'));
        ex.Message.ShouldContain("Version 2");
        ex.Message.ShouldContain("SubscribeFromPriorVersionMark()");
        ex.Message.ShouldContain("https://github.com/JasperFx/marten/issues/5632");
    }

    [Fact]
    public void a_version_bumped_composite_projecting_an_aggregate_is_refused()
    {
        var ex = refused(opts => opts.Projections.CompositeProjectionFor("PriorMarkComposite", c =>
        {
            c.Version = 2;
            c.Options.SubscribeFromPriorVersionMark("tallies-v2");
            c.Add(new PriorMarkTallyProjection(1, false));
        }));

        ex.Message.ShouldContain("Composite projection 'PriorMarkComposite'");
        ex.Message.ShouldContain(typeof(PriorMarkTally).FullName!.Replace('+', '.'));
    }

    // The multi-stream refusal and the four accepted registrations moved to the shared ProjectionValidationCompliance
    // (jasperfx#1472). What stays: the single-stream refusal, for the parts of Marten's message the shared fact does
    // not assert, and the composite refusal, which the shared suite leaves to the products.
}

public record PriorMarkCounted(Guid TotalId);

public class PriorMarkTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public partial class PriorMarkTallyProjection: SingleStreamProjection<PriorMarkTally, Guid>
{
    public PriorMarkTallyProjection(uint version, bool subscribeFromPriorVersionMark)
    {
        Version = version;
        if (subscribeFromPriorVersionMark) Options.SubscribeFromPriorVersionMark("tallies-v2");
    }

    public void Apply(PriorMarkTally tally, PriorMarkCounted _) => tally.Count++;
}
