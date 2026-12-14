#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

#region sample_marten_stream_identity_tag_types

// A folio's tag: its value IS the identity of the folio's stream
public record FolioId(Guid Value);

// A guest's tag, a second stream identity, for the ambiguity rule
public record GuestId(Guid Value);

// A room's tag: an int can't key a stream, so it stays a plain tag
public record RoomNumber(int Value);

#endregion

public record FolioOpened(FolioId Folio, decimal Deposit);

public record FolioCharged(decimal Amount);

public record FolioSettled(decimal Total);

public record GuestCheckedIn(FolioId Folio, GuestId Guest);

// The boundary's view of one folio, folded from the events carrying its tag
[BoundaryAggregate]
public class FolioBalance
{
    public decimal Deposit { get; set; }
    public decimal Charged { get; set; }

    public void Apply(FolioOpened e) => Deposit = e.Deposit;
    public void Apply(FolioCharged e) => Charged += e.Amount;
}

// A plain single-stream snapshot, keyed by the folio's stream
public class Folio
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }
    public bool Settled { get; set; }

    public static Folio Create(FolioOpened e) => new() { Total = e.Deposit };
    public void Apply(FolioCharged e) => Total += e.Amount;
    public void Apply(FolioSettled e) => Settled = true;
}

/// <summary>
///     jasperfx#1419: a DCB tag type declared a stream identity. Marten's boundary is the shared
///     <c>EventBoundary&lt;T&gt;</c>, so the routing and the startup validation come with the JasperFx bump; these are
///     Marten's own checks on top of the shared <c>DcbStreamIdentityTagCompliance</c> suite.
/// </summary>
public class stream_identity_tags: OneOffConfigurationsContext
{
    private void configure()
    {
        StoreOptions(opts =>
        {
            #region sample_marten_registering_a_stream_identity_tag

            // Events a DCB boundary appends with a FolioId tag go to the folio's stream
            opts.Events.RegisterTagType<FolioId>("folio").AsStreamIdentity();
            opts.Events.RegisterTagType<GuestId>("guest").AsStreamIdentity();

            // A plain tag, as before
            opts.Events.RegisterTagType<RoomNumber>("room");

            // So Folio can be an ordinary snapshot of that stream
            opts.Projections.Snapshot<Folio>(SnapshotLifecycle.Inline);

            #endregion
        });
    }

    private async Task<FolioId> openFolioAsync(decimal deposit)
    {
        var folio = new FolioId(Guid.NewGuid());

        await using var session = theStore.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<FolioBalance>(new EventTagQuery().Or<FolioId>(folio));
        boundary.AppendOne(session.Events.BuildEvent(new FolioOpened(folio, deposit)).WithTag(folio));
        await session.SaveChangesAsync();

        return folio;
    }

    [Fact]
    public async Task a_boundary_appends_to_the_stream_the_tag_keys()
    {
        configure();
        var folio = await openFolioAsync(100m);

        #region sample_marten_appending_through_a_stream_identity_tag

        await using var session = theStore.LightweightSession();

        var boundary = await session.Events.FetchForWritingByTags<FolioBalance>(new EventTagQuery().Or<FolioId>(folio));

        // Tagged with the folio and with a plain room tag: the folio's tag picks the stream
        boundary.AppendOne(session.Events.BuildEvent(new FolioCharged(25m)).WithTag(folio, new RoomNumber(101)));
        boundary.AppendOne(session.Events.BuildEvent(new FolioSettled(125m)).WithTag(folio));

        await session.SaveChangesAsync();

        #endregion

        var events = await theSession.Events.FetchStreamAsync(folio.Value);
        events.Select(x => x.Data.GetType()).ShouldBe([typeof(FolioOpened), typeof(FolioCharged), typeof(FolioSettled)]);
        events.Select(x => x.Version).ShouldBe([1L, 2L, 3L]);

        var state = await theSession.Events.FetchStreamStateAsync(folio.Value);
        state.ShouldNotBeNull().Version.ShouldBe(3);

        var document = await theSession.LoadAsync<Folio>(folio.Value);
        document.ShouldNotBeNull();
        document.Total.ShouldBe(125m);
        document.Settled.ShouldBeTrue();
    }

    [Fact]
    public async Task a_second_decision_over_the_same_tag_fails_the_dcb_check()
    {
        configure();
        var folio = await openFolioAsync(100m);
        var query = new EventTagQuery().Or<FolioId>(folio);

        await using var first = theStore.LightweightSession();
        var firstBoundary = await first.Events.FetchForWritingByTags<FolioBalance>(query);

        await using var second = theStore.LightweightSession();
        var secondBoundary = await second.Events.FetchForWritingByTags<FolioBalance>(query);
        secondBoundary.AppendOne(second.Events.BuildEvent(new FolioCharged(10m)).WithTag(folio));
        await second.SaveChangesAsync();

        firstBoundary.AppendOne(first.Events.BuildEvent(new FolioCharged(20m)).WithTag(folio));
        await Should.ThrowAsync<DcbConcurrencyException>(() => first.SaveChangesAsync());

        // Only the winner's event reached the folio's stream
        (await theSession.Events.FetchStreamAsync(folio.Value)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task a_writer_holding_the_stream_fails_its_own_version_check()
    {
        configure();
        var folio = await openFolioAsync(100m);

        await using var holder = theStore.LightweightSession();
        var stream = await holder.Events.FetchForWriting<Folio>(folio.Value);

        await using var decider = theStore.LightweightSession();
        var boundary = await decider.Events.FetchForWritingByTags<FolioBalance>(new EventTagQuery().Or<FolioId>(folio));
        boundary.AppendOne(decider.Events.BuildEvent(new FolioCharged(5m)).WithTag(folio));
        await decider.SaveChangesAsync();

        stream.AppendOne(new FolioCharged(7m));
        await Should.ThrowAsync<ConcurrencyException>(() => holder.SaveChangesAsync());
    }

    [Fact]
    public async Task two_stream_identity_values_on_one_event_are_refused()
    {
        configure();
        var folio = await openFolioAsync(100m);

        await using var session = theStore.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<FolioBalance>(new EventTagQuery().Or<FolioId>(folio));

        await Should.ThrowAsync<AmbiguousTagStreamException>(async () =>
        {
            boundary.AppendOne(session.Events.BuildEvent(new GuestCheckedIn(folio, new GuestId(Guid.NewGuid())))
                .WithTag(folio, new GuestId(Guid.NewGuid())));
            await session.SaveChangesAsync();
        });
    }

    [Fact]
    public async Task the_primary_stream_identity_wins()
    {
        StoreOptions(opts =>
        {
            opts.Events.RegisterTagType<FolioId>("folio").AsStreamIdentity(primary: true);
            opts.Events.RegisterTagType<GuestId>("guest").AsStreamIdentity();
        });

        var folio = new FolioId(Guid.NewGuid());
        var guest = new GuestId(Guid.NewGuid());

        await using var session = theStore.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<FolioBalance>(new EventTagQuery().Or<FolioId>(folio));
        boundary.AppendOne(session.Events.BuildEvent(new GuestCheckedIn(folio, guest)).WithTag(guest, folio));
        await session.SaveChangesAsync();

        (await theSession.Events.FetchStreamAsync(folio.Value)).Count.ShouldBe(1);
        (await theSession.Events.FetchStreamAsync(guest.Value)).ShouldBeEmpty();
    }

    [Fact]
    public void a_string_stream_identity_on_a_guid_store_is_refused_when_the_store_is_built()
    {
        Should.Throw<Exception>(() => StoreOptions(opts =>
        {
            opts.Events.RegisterTagType<StringFolioCode>("folio_code").AsStreamIdentity();
        }))
            .Message.ShouldContain(nameof(StringFolioCode));
    }

    [Fact]
    public async Task the_usage_descriptor_says_which_tag_types_are_stream_identities()
    {
        StoreOptions(opts =>
        {
            opts.Events.RegisterTagType<FolioId>("folio").AsStreamIdentity(primary: true);
            opts.Events.RegisterTagType<RoomNumber>("room");
        });

        var usage = await ((IEventStore)theStore).TryCreateUsage(TestContext.Current.CancellationToken);
        usage.ShouldNotBeNull();

        var folio = usage.TagTypes.Single(x => x.TagType == typeof(FolioId).FullName);
        folio.IsStreamIdentity.ShouldBeTrue();
        folio.IsPrimaryStreamIdentity.ShouldBeTrue();

        usage.TagTypes.Single(x => x.TagType == typeof(RoomNumber).FullName).IsStreamIdentity.ShouldBeFalse();
    }
}

public record StringFolioCode(string Value);
