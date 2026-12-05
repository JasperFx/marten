#nullable enable
using System;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

#region sample_identity_from_tag_events

// The tag type: a strong-typed identifier wrapping one value
public record MemberId(Guid Value);

// Every event that's about a library member says which one
public interface IMemberEvent
{
    Guid Member { get; }
}

// Each loan is its own stream
public record BookBorrowed(Guid Member, string Title): IMemberEvent;
public record BookReturned(Guid Member, string Title): IMemberEvent;

// And so is each fine
public record FineIssued(Guid Member, decimal Amount): IMemberEvent;
public record FinePaid(Guid Member, decimal Amount): IMemberEvent;

#endregion

#region sample_identity_from_tag_projection

public class MemberActivity
{
    public Guid Id { get; set; }
    public int BooksBorrowed { get; set; }
    public int BooksOut { get; set; }
    public decimal FinesOwed { get; set; }
}

public class MemberActivityProjection: MultiStreamProjection<MemberActivity, Guid>
{
    public MemberActivityProjection()
    {
        // Every event tagged with a MemberId goes to the member the tag names,
        // whichever stream it was appended to
        IdentityFromTag<MemberId>();
    }

    public void Apply(BookBorrowed e, MemberActivity activity)
    {
        activity.BooksBorrowed++;
        activity.BooksOut++;
    }

    public void Apply(BookReturned e, MemberActivity activity) => activity.BooksOut--;

    public void Apply(FineIssued e, MemberActivity activity) => activity.FinesOwed += e.Amount;

    public void Apply(FinePaid e, MemberActivity activity) => activity.FinesOwed -= e.Amount;
}

#endregion

/// <summary>
///     marten#6224: the executable source of the <c>IdentityFromTag&lt;TTag&gt;()</c> samples in
///     <c>docs/events/dcb.md</c> and <c>docs/events/projections/multi-stream-projections.md</c>.
/// </summary>
public class identity_from_tag_documentation_samples: OneOffConfigurationsContext
{
    private static readonly TimeSpan Generous = 60.Seconds();

    private readonly Guid alice = Guid.NewGuid();
    private readonly Guid bob = Guid.NewGuid();

    private static void tagMembersWithARule(StoreOptions opts)
    {
        #region sample_identity_from_tag_with_a_tag_rule

        // One tag table, mt_event_tag_member
        opts.Events.RegisterTagType<MemberId>("member");

        // Tag every member event with its member when the event is built,
        // whatever stream it goes to
        opts.Events.TagWith<IMemberEvent>(e => new MemberId(e.Member));

        #endregion
    }

    private static void tagMembersWithTagEventsBy(StoreOptions opts)
    {
        #region sample_identity_from_tag_with_tag_events_by

        opts.Events.RegisterTagType<MemberId>("member");

        // The same tags, from one place that knows what every event is about
        opts.Events.TagEventsBy(data => data switch
        {
            IMemberEvent e => [new MemberId(e.Member)],
            _ => Array.Empty<object>()
        });

        #endregion
    }

    private async Task appendLibraryActivityAsync()
    {
        #region sample_identity_from_tag_appending_across_streams

        await using var session = theStore.LightweightSession();

        // Alice borrows two books and returns one. Every loan is a separate stream
        var dune = session.Events.StartStream(new BookBorrowed(alice, "Dune")).Id;
        session.Events.StartStream(new BookBorrowed(alice, "Emma"));
        session.Events.Append(dune, new BookReturned(alice, "Dune"));

        // Bob borrows one book, and runs up a fine that he pays half of
        session.Events.StartStream(new BookBorrowed(bob, "Ulysses"));
        var fine = session.Events.StartStream(new FineIssued(bob, 4m)).Id;
        session.Events.Append(fine, new FinePaid(bob, 2m));

        // No explicit WithTag() anywhere: the tag rule tagged every event
        await session.SaveChangesAsync();

        #endregion
    }

    private async Task<MemberActivity> activityAsync(Guid member)
    {
        await using var query = theStore.QuerySession();
        var activity = await query.LoadAsync<MemberActivity>(member, TestContext.Current.CancellationToken);
        return activity.ShouldNotBeNull();
    }

    private async Task theLibraryActivityShouldBeProjectedAsync()
    {
        var aliceActivity = await activityAsync(alice);
        aliceActivity.BooksBorrowed.ShouldBe(2);
        aliceActivity.BooksOut.ShouldBe(1);
        aliceActivity.FinesOwed.ShouldBe(0m);

        var bobActivity = await activityAsync(bob);
        bobActivity.BooksBorrowed.ShouldBe(1);
        bobActivity.BooksOut.ShouldBe(1);
        bobActivity.FinesOwed.ShouldBe(2m);
    }

    [Fact]
    public async Task inline_projection_groups_events_from_many_streams_by_their_tag()
    {
        StoreOptions(opts =>
        {
            tagMembersWithARule(opts);

            #region sample_registering_an_inline_identity_from_tag_projection

            // Updated in the same transaction as the events
            opts.Projections.Add<MemberActivityProjection>(ProjectionLifecycle.Inline);

            #endregion
        });

        await appendLibraryActivityAsync();

        // Inline, so the documents are there as soon as SaveChangesAsync() returns
        await theLibraryActivityShouldBeProjectedAsync();

        // Throw the documents away, and the rebuild brings them back from the tags stored with the events
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(MemberActivity));

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<MemberActivityProjection>(TestContext.Current.CancellationToken);

        await theLibraryActivityShouldBeProjectedAsync();
    }

    [Fact]
    public async Task async_projection_groups_by_tag_and_rebuilds_from_the_stored_tags()
    {
        StoreOptions(opts =>
        {
            tagMembersWithARule(opts);
            opts.Projections.Add<MemberActivityProjection>(ProjectionLifecycle.Async);
        });

        await appendLibraryActivityAsync();

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await theStore.WaitForNonStaleProjectionDataAsync(Generous);

        await theLibraryActivityShouldBeProjectedAsync();

        await daemon.StopAllAsync();

        #region sample_rebuilding_an_identity_from_tag_projection

        // The daemon reads each event's stored tags back from the tag tables,
        // and groups the events again by member
        await daemon.RebuildProjectionAsync<MemberActivityProjection>(TestContext.Current.CancellationToken);

        #endregion

        await theLibraryActivityShouldBeProjectedAsync();
    }

    [Fact]
    public async Task tag_events_by_feeds_the_same_projection()
    {
        StoreOptions(opts =>
        {
            tagMembersWithTagEventsBy(opts);
            opts.Projections.Add<MemberActivityProjection>(ProjectionLifecycle.Inline);
        });

        await appendLibraryActivityAsync();

        await theLibraryActivityShouldBeProjectedAsync();

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<MemberActivityProjection>(TestContext.Current.CancellationToken);

        await theLibraryActivityShouldBeProjectedAsync();
    }
}
