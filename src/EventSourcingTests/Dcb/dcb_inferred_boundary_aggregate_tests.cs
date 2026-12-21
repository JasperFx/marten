#nullable enable
using System;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public record SeatHolderId(Guid Value);

public record SeatReserved(string Section);
public record SeatReleased(string Section);

#region sample_marten_dcb_inferred_boundary_aggregate
// A boundary aggregate with no [BoundaryAggregate] marker and no identity. The
// FetchForWritingByTags<SeatCount>() and AggregateByTagsAsync<SeatCount>() calls
// below, in this same assembly, are what make the source generator treat it as one
// (jasperfx#1454, marten#6362).
public class SeatCount
{
    public int Reserved { get; set; }

    public void Apply(SeatReserved _) => Reserved++;
    public void Apply(SeatReleased _) => Reserved--;
}
#endregion

[Collection("OneOffs")]
public class dcb_inferred_boundary_aggregate_tests: OneOffConfigurationsContext, IAsyncLifetime
{
    public override ValueTask InitializeAsync()
    {
        // The default Guid stream identity: before #6362, an identity-less aggregate without the
        // attribute fell back to a Guid-keyed projection and missed the string-keyed evolver the
        // generator emitted for it.
        StoreOptions(opts =>
        {
            opts.Events.AddEventType<SeatReserved>();
            opts.Events.AddEventType<SeatReleased>();
            opts.Events.RegisterTagType<SeatHolderId>("seat_holder");
        });

        return default;
    }

    public override ValueTask DisposeAsync() => base.DisposeAsync();

    [Fact]
    public void the_inferred_aggregate_is_a_boundary_aggregate()
    {
        typeof(SeatCount).IsDefined(typeof(BoundaryAggregateAttribute), false).ShouldBeFalse();
        BoundaryAggregates.IsBoundaryAggregate(typeof(SeatCount)).ShouldBeTrue();
    }

    [Fact]
    public async Task fetch_for_writing_and_aggregate_by_tags_with_an_inferred_boundary_aggregate()
    {
        var holder = new SeatHolderId(Guid.NewGuid());

        var reserved = theSession.Events.BuildEvent(new SeatReserved("A"));
        reserved.WithTag(holder);
        theSession.Events.Append(Guid.NewGuid(), reserved);
        await theSession.SaveChangesAsync();

        var query = new EventTagQuery().Or<SeatHolderId>(holder);

        await using (var session = theStore.LightweightSession())
        {
            var boundary = await session.Events.FetchForWritingByTags<SeatCount>(query);
            boundary.Aggregate.ShouldNotBeNull();
            boundary.Aggregate!.Reserved.ShouldBe(1);

            var another = session.Events.BuildEvent(new SeatReserved("B"));
            another.WithTag(holder);
            boundary.AppendOne(another);
            await session.SaveChangesAsync();
        }

        await using var query2 = theStore.QuerySession();
        var after = await query2.Events.AggregateByTagsAsync<SeatCount>(query);
        after.ShouldNotBeNull();
        after!.Reserved.ShouldBe(2);
    }
}
