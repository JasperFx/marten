#nullable enable
using System;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

#region sample_marten_single_tag_projection

// A room's events are spread over many streams: bookings, cleanings, repairs
public record RoomBooked(int Nights);
public record RoomCleaned;
public record RoomRetired;

public class Room
{
    public int Id { get; set; }
    public int Nights { get; set; }
    public int Cleanings { get; set; }
}

// One Room document per RoomNumber tag value, keyed by the int the tag wraps
public partial class RoomProjection: SingleTagProjection<Room, RoomNumber, int>
{
    public Room Create(RoomBooked e) => new() { Nights = e.Nights };

    public void Apply(RoomBooked e, Room room) => room.Nights += e.Nights;

    public void Apply(RoomCleaned e, Room room) => room.Cleanings++;

    public bool ShouldDelete(RoomRetired e) => true;
}

#endregion

#region sample_marten_single_tag_projection_keyed_by_the_tag

// A tag that is a strong-typed identifier struct can be the document's identity itself
public record struct SuiteNumber(int Value);

public class SuiteCard
{
    public SuiteNumber Id { get; set; }
    public int Nights { get; set; }
}

public partial class SuiteCardProjection: SingleTagProjection<SuiteCard, SuiteNumber>
{
    public SuiteCard Create(RoomBooked e) => new() { Nights = e.Nights };

    public void Apply(RoomBooked e, SuiteCard card) => card.Nights += e.Nights;
}

#endregion

#region sample_marten_aggregate_by_tag_document

// No projection class at all: the document says which tag groups its events
[AggregateByTag(typeof(RoomNumber))]
public class Housekeeping
{
    // Marten needs an identity member: the value the tag wraps, or the tag itself
    public int Id { get; set; }
    public int Cleanings { get; set; }

    public static Housekeeping Create(RoomBooked e) => new();

    public void Apply(RoomCleaned e) => Cleanings++;
}

#endregion

[AggregateByTag(typeof(RoomNumber))]
public class RoomLog
{
    public int Cleanings { get; set; }

    public static RoomLog Create(RoomBooked e) => new();

    public void Apply(RoomCleaned e) => Cleanings++;
}

/// <summary>
///     jasperfx#1420: Marten's <see cref="SingleTagProjection{TDoc,TTag,TId}" />, <c>[AggregateByTag]</c> documents and
///     <c>Advanced.RebuildSingleTagAsync&lt;T&gt;</c>, beyond the shared <c>SingleTagProjectionCompliance</c> suite: a
///     projection subclass, the struct-tag identity, the asynchronous paths and the refusals.
/// </summary>
public class single_tag_projections: OneOffConfigurationsContext
{
    private static readonly TimeSpan Generous = 60.Seconds();

    // Every event in a stream of its own: only the tag brings a room's events together
    private async Task appendAsync(object body, params int[] rooms)
    {
        await using var session = theStore.LightweightSession();
        var e = session.Events.BuildEvent(body);
        foreach (var room in rooms)
        {
            e.WithTag(new RoomNumber(room));
            e.WithTag(new SuiteNumber(room));
        }

        session.Events.StartStream(Guid.NewGuid(), e);
        await session.SaveChangesAsync();
    }

    private async Task seedAsync()
    {
        await appendAsync(new RoomBooked(3), 101);
        await appendAsync(new RoomCleaned(), 101);
        await appendAsync(new RoomBooked(2), 102);
        await appendAsync(new RoomCleaned(), 101, 102);
    }

    private async Task<T?> loadAsync<T>(object id) where T : class
    {
        await using var query = theStore.QuerySession();
        return id switch
        {
            int i => await query.LoadAsync<T>(i),
            _ => await query.LoadAsync<T>(id)
        };
    }

    private async Task corruptAsync<T>(T document) where T : notnull
    {
        await using var session = theStore.LightweightSession();
        session.Store(document);
        await session.SaveChangesAsync();
    }

    private void registerTags(StoreOptions opts)
    {
        opts.Events.RegisterTagType<RoomNumber>("room");
        opts.Events.RegisterTagType<SuiteNumber>("suite");
    }

    [Fact]
    public async Task an_inline_projection_subclass_folds_events_from_many_streams_by_tag()
    {
        StoreOptions(opts =>
        {
            #region sample_marten_registering_a_single_tag_projection

            opts.Events.RegisterTagType<RoomNumber>("room");
            opts.Projections.Add<RoomProjection>(ProjectionLifecycle.Inline);

            #endregion

            opts.Events.RegisterTagType<SuiteNumber>("suite");
        });

        await seedAsync();

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(2);

        (await loadAsync<Room>(102)).ShouldNotBeNull().Cleanings.ShouldBe(1);

        await appendAsync(new RoomRetired(), 101);
        (await loadAsync<Room>(101)).ShouldBeNull();
        (await loadAsync<Room>(102)).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_struct_tag_can_be_the_documents_identity()
    {
        StoreOptions(opts =>
        {
            registerTags(opts);
            opts.Projections.Add<SuiteCardProjection>(ProjectionLifecycle.Inline);
        });

        await seedAsync();
        await appendAsync(new RoomBooked(4), 101);

        (await loadAsync<SuiteCard>(new SuiteNumber(101))).ShouldNotBeNull().Nights.ShouldBe(7);
    }

    [Fact]
    public async Task an_aggregate_by_tag_document_registers_with_snapshot()
    {
        StoreOptions(opts =>
        {
            registerTags(opts);

            #region sample_marten_registering_an_aggregate_by_tag_document

            opts.Events.RegisterTagType<RoomNumber>("room");
            opts.Projections.Snapshot<Housekeeping>(SnapshotLifecycle.Inline);

            #endregion
        });

        await seedAsync();

        (await loadAsync<Housekeeping>(101)).ShouldNotBeNull().Cleanings.ShouldBe(2);
        (await loadAsync<Housekeeping>(102)).ShouldNotBeNull().Cleanings.ShouldBe(1);
    }

    [Fact]
    public void an_aggregate_by_tag_document_without_an_identity_member_is_refused()
    {
        var ex = Should.Throw<Exception>(() => StoreOptions(opts =>
        {
            registerTags(opts);
            opts.Projections.Snapshot<RoomLog>(SnapshotLifecycle.Inline);
        }));

        ex.ToString().ShouldContain("identity member");
    }

    [Fact]
    public async Task an_aggregate_by_tag_document_in_a_composite()
    {
        StoreOptions(opts =>
        {
            registerTags(opts);
            opts.Projections.CompositeProjectionFor("rooms", composite => composite.Snapshot<Housekeeping>());
        });

        await seedAsync();

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await theStore.WaitForNonStaleProjectionDataAsync(Generous);

        (await loadAsync<Housekeeping>(101)).ShouldNotBeNull().Cleanings.ShouldBe(2);
    }

    [Fact]
    public async Task a_single_tag_projection_and_an_aggregate_by_tag_document_in_one_composite()
    {
        StoreOptions(opts =>
        {
            #region sample_marten_single_tag_projection_in_a_composite

            opts.Events.RegisterTagType<RoomNumber>("room");

            // The composite reads the stored tags back for its tag-grouped members
            opts.Projections.CompositeProjectionFor("rooms", composite =>
            {
                composite.Add<RoomProjection>();
                composite.Snapshot<Housekeeping>();
            });

            #endregion
        });

        #region sample_marten_tagging_events_for_a_single_tag_projection

        await using var session = theStore.LightweightSession();

        // Each event is in a stream of its own; the RoomNumber tag says which room it is about
        var booking = session.Events.BuildEvent(new RoomBooked(3));
        booking.WithTag(new RoomNumber(101));
        session.Events.StartStream(Guid.NewGuid(), booking);

        // One cleaning round covers two rooms, so it folds into both rooms' documents
        var cleaning = session.Events.BuildEvent(new RoomCleaned());
        cleaning.WithTag(new RoomNumber(101), new RoomNumber(102));
        session.Events.StartStream(Guid.NewGuid(), cleaning);

        await session.SaveChangesAsync();

        #endregion

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await theStore.WaitForNonStaleProjectionDataAsync(Generous);

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(1);

        (await loadAsync<Housekeeping>(101)).ShouldNotBeNull().Cleanings.ShouldBe(1);
    }

    [Fact]
    public async Task rebuilding_one_tag_value_of_an_inline_projection()
    {
        StoreOptions(opts =>
        {
            registerTags(opts);
            opts.Projections.Add<RoomProjection>(ProjectionLifecycle.Inline);
        });

        await seedAsync();
        await corruptAsync(new Room { Id = 101, Nights = 99, Cleanings = 99 });
        await corruptAsync(new Room { Id = 102, Nights = 99, Cleanings = 99 });

        #region sample_marten_rebuilding_one_tag_value

        // The tag, or the int it wraps
        await theStore.Advanced.RebuildSingleTagAsync<Room>(new RoomNumber(101));

        #endregion

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(2);

        // Only that tag value's document
        (await loadAsync<Room>(102)).ShouldNotBeNull().Nights.ShouldBe(99);

        await theStore.Advanced.RebuildSingleTagAsync<Room>(102);
        (await loadAsync<Room>(102)).ShouldNotBeNull().Nights.ShouldBe(2);
    }

    [Fact]
    public async Task rebuilding_an_async_projection_with_no_daemon_folds_up_to_the_committed_position()
    {
        StoreOptions(opts =>
        {
            registerTags(opts);
            opts.Projections.Add<RoomProjection>(ProjectionLifecycle.Async);
        });

        await seedAsync();

        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();
            await theStore.WaitForNonStaleProjectionDataAsync(Generous);
            await daemon.StopAllAsync();
        }

        // After the shard's committed position: the daemon applies this when it next runs
        await appendAsync(new RoomBooked(10), 101);
        await corruptAsync(new Room { Id = 101, Nights = 99, Cleanings = 99 });

        await theStore.Advanced.RebuildSingleTagAsync<Room>(new RoomNumber(101));

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(2);

        // And the daemon picks up from there without applying anything twice
        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();
            await theStore.WaitForNonStaleProjectionDataAsync(Generous);
            await daemon.StopAllAsync();
        }

        (await loadAsync<Room>(101)).ShouldNotBeNull().Nights.ShouldBe(13);
    }

    [Fact]
    public async Task rebuilding_an_async_projection_goes_through_the_running_daemon()
    {
        StoreOptions(opts =>
        {
            registerTags(opts);

            #region sample_marten_registering_an_async_single_tag_projection

            // The async daemon reads each event's stored RoomNumber tags back to group it
            opts.Projections.Add<RoomProjection>(ProjectionLifecycle.Async);

            #endregion
        });

        await seedAsync();

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await theStore.WaitForNonStaleProjectionDataAsync(Generous);

        await corruptAsync(new Room { Id = 101, Nights = 99, Cleanings = 99 });

        await theStore.Advanced.RebuildSingleTagAsync<Room>(new RoomNumber(101));

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(2);
    }

    [Fact]
    public async Task rebuilding_refuses_a_document_no_single_tag_projection_produces()
    {
        StoreOptions(opts =>
        {
            registerTags(opts);
            opts.Projections.Add<RoomProjection>(ProjectionLifecycle.Inline);
        });

        await Should.ThrowAsync<ArgumentException>(() =>
            theStore.Advanced.RebuildSingleTagAsync<Housekeeping>(new RoomNumber(101)));

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            theStore.Advanced.RebuildSingleTagAsync<Room>(Guid.NewGuid()));
    }
}
