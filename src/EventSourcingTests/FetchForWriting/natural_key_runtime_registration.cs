using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.FetchForWriting;

public sealed record LockerCode(string Value);

public sealed record LockerAssigned(Guid Id, string Code);

public sealed record LockerOpened;

public sealed record UnrelatedThingHappened(string Name);

public sealed class Locker
{
    public Guid Id { get; set; }

    [NaturalKey]
    public LockerCode Code { get; set; } = null!;

    public int Openings { get; set; }

    [NaturalKeySource]
    public void Apply(LockerAssigned e)
    {
        Id = e.Id;
        Code = new LockerCode(e.Code);
    }

    public void Apply(LockerOpened e) => Openings++;
}

/// <summary>
///     #6298: the first fetch by an owned natural key registers an Inline snapshot after the store is built. The
///     registration publishes a new <c>Projections.All</c> (jasperfx#1413) instead of appending to the live list, and the
///     inline projections are rebuilt from it, so the projection runs even when a save already built them.
/// </summary>
public class natural_key_runtime_registration: OneOffConfigurationsContext
{
    [Fact]
    public async Task a_projection_registered_after_the_first_save_still_runs_inline()
    {
        StoreOptions(_ => { });

        // Builds the store's inline projections before the natural key projection exists
        theSession.Events.StartStream(Guid.NewGuid(), new UnrelatedThingHappened("first"));
        await theSession.SaveChangesAsync();

        var code = new LockerCode("L-1");
        await using (var session = theStore.LightweightSession())
        {
            var stream = await session.Events.FetchForWriting<Locker, LockerCode>(code);
            stream.Aggregate.ShouldBeNull();
        }

        await using (var session = theStore.LightweightSession())
        {
            var id = Guid.NewGuid();
            session.Events.StartStream<Locker>(id, new LockerAssigned(id, code.Value), new LockerOpened());
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            var latest = await session.Events.FetchLatest<Locker, LockerCode>(code);
            latest.ShouldNotBeNull().Openings.ShouldBe(1);

            // The inline snapshot ran too
            (await session.LoadAsync<Locker>(latest.Id)).ShouldNotBeNull().Openings.ShouldBe(1);
        }
    }

    [Fact]
    public async Task concurrent_first_fetches_register_one_projection_while_others_read()
    {
        StoreOptions(_ => { });

        theSession.Events.StartStream(Guid.NewGuid(), new UnrelatedThingHappened("first"));
        await theSession.SaveChangesAsync();

        var tasks = new List<Task>();

        for (var i = 0; i < 8; i++)
        {
            var code = new LockerCode("C-" + i);
            tasks.Add(Task.Run(async () =>
            {
                await using var session = theStore.LightweightSession();
                (await session.Events.FetchForWriting<Locker, LockerCode>(code)).Aggregate.ShouldBeNull();
            }));

            // Readers of Projections.All and of the inline projections, at the same time
            tasks.Add(Task.Run(async () =>
            {
                await using var session = theStore.LightweightSession();
                session.Events.StartStream(Guid.NewGuid(), new UnrelatedThingHappened("racing"));
                await session.SaveChangesAsync();
                theStore.Options.Projections.All.Count(x => x is IAggregateProjection).ShouldBeLessThanOrEqualTo(1);
            }));
        }

        await Task.WhenAll(tasks);

        theStore.Options.Projections.All.OfType<IAggregateProjection>()
            .Count(x => x.AggregateType == typeof(Locker)).ShouldBe(1);

        // And the one registered projection is live for every later save
        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<Locker>(id, new LockerAssigned(id, "C-3"));
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            (await session.Events.FetchLatest<Locker, LockerCode>(new LockerCode("C-3"))).ShouldNotBeNull().Id
                .ShouldBe(id);
        }
    }
}
