#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
/// #6314: the DCB reads folded and returned events marked as skipped (<c>is_skipped</c>), which every other read
/// of the event store leaves out under <c>EnableEventSkippingInProjectionsOrSubscriptions</c> (the daemon, the
/// Live plans, and since #6302 the Async FetchForWriting plans). Decided 2026-12-15: every DCB read treats a
/// skipped event as absent.
/// </summary>
/// <summary>
/// One store per DCB storage mode, shared by every theory row that uses it, instead of a new store and a dropped
/// schema per row (#6364).
/// </summary>
public class Bug6314SkippedEventsFixture: MultiStoreFixture
{
    public Bug6314SkippedEventsFixture(): base("bug6314")
    {
        foreach (var mode in new[] { DcbStorageMode.TagTables, DcbStorageMode.HStore })
        {
            Profile(KeyFor(mode), opts =>
            {
                opts.NameDataLength = 100;
                opts.Events.DcbStorageMode = mode;
                opts.Events.AddEventType<StudentEnrolled>();
                opts.Events.AddEventType<AssignmentSubmitted>();
                opts.Events.RegisterTagType<CourseId>("course").ForAggregate<StudentCourseEnrollment>();
                opts.Projections.LiveStreamAggregation<StudentCourseEnrollment>();
            });
        }
    }
}

public class Bug_6314_dcb_reads_leave_skipped_events_out: MultiStoreContext<Bug6314SkippedEventsFixture>
{
    public Bug_6314_dcb_reads_leave_skipped_events_out(Bug6314SkippedEventsFixture fixture): base(fixture)
    {
    }

    private void configure(DcbStorageMode mode)
    {
        UseProfile(MultiStoreFixture.KeyFor(mode));
    }

    /// <summary>
    /// One course with two tagged events, the second marked skipped, and a second course whose only tagged
    /// event is marked skipped.
    /// </summary>
    private async Task<(CourseId course, CourseId onlySkipped)> seed()
    {
        var course = new CourseId(Guid.NewGuid());
        var onlySkipped = new CourseId(Guid.NewGuid());

        var enrolled = theSession.Events.BuildEvent(new StudentEnrolled("Alice", "Math"));
        enrolled.WithTag(course);
        var bad = theSession.Events.BuildEvent(new AssignmentSubmitted("poison", 0));
        bad.WithTag(course);
        var lonely = theSession.Events.BuildEvent(new AssignmentSubmitted("lonely", 0));
        lonely.WithTag(onlySkipped);

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        theSession.Events.Append(first, enrolled, bad);
        theSession.Events.Append(second, lonely);
        await theSession.SaveChangesAsync();

        // Read the sequences back rather than trusting the appended IEvent objects under every append mode
        await using var query = theStore.QuerySession();
        var badSequence = (await query.Events.FetchStreamAsync(first)).Single(x => x.Data is AssignmentSubmitted).Sequence;
        var lonelySequence = (await query.Events.FetchStreamAsync(second)).Single().Sequence;

        await theStore.Storage.Database.MarkEventsAsSkipped([badSequence, lonelySequence]);

        return (course, onlySkipped);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task query_by_tags_leaves_skipped_events_out(DcbStorageMode mode)
    {
        configure(mode);
        var (course, _) = await seed();

        await using var query = theStore.QuerySession();
        var events = await query.Events.QueryByTagsAsync(new EventTagQuery().Or<CourseId>(course));

        events.Single().Data.ShouldBeOfType<StudentEnrolled>();
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task aggregate_by_tags_does_not_fold_skipped_events(DcbStorageMode mode)
    {
        configure(mode);
        var (course, _) = await seed();

        await using var query = theStore.QuerySession();
        var aggregate = await query.Events.AggregateByTagsAsync<StudentCourseEnrollment>(
            new EventTagQuery().Or<CourseId>(course));

        aggregate.ShouldNotBeNull();
        aggregate.StudentName.ShouldBe("Alice");
        aggregate.Assignments.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task events_exist_does_not_count_a_skipped_event(DcbStorageMode mode)
    {
        configure(mode);
        var (course, onlySkipped) = await seed();

        await using var query = theStore.QuerySession();
        (await query.Events.EventsExistAsync(new EventTagQuery().Or<CourseId>(onlySkipped))).ShouldBeFalse();
        (await query.Events.EventsExistAsync(new EventTagQuery().Or<CourseId>(course))).ShouldBeTrue();
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task batched_reads_leave_skipped_events_out(DcbStorageMode mode)
    {
        configure(mode);
        var (course, onlySkipped) = await seed();

        await using var query = theStore.QuerySession();
        var batch = query.CreateBatchQuery();
        var events = batch.Events.QueryByTags(new EventTagQuery().Or<CourseId>(course));
        var aggregate = batch.Events.AggregateByTags<StudentCourseEnrollment>(new EventTagQuery().Or<CourseId>(course));
        var exists = batch.Events.EventsExist(new EventTagQuery().Or<CourseId>(onlySkipped));
        await batch.Execute();

        (await events).Single().Data.ShouldBeOfType<StudentEnrolled>();
        (await aggregate)!.Assignments.ShouldBeEmpty();
        (await exists).ShouldBeFalse();
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task fetch_for_writing_by_tags_does_not_fold_skipped_events_and_can_still_save(DcbStorageMode mode)
    {
        configure(mode);
        var (course, _) = await seed();

        await using var session = theStore.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<StudentCourseEnrollment>(
            new EventTagQuery().Or<CourseId>(course));

        boundary.Events.Single().Data.ShouldBeOfType<StudentEnrolled>();
        boundary.Aggregate!.Assignments.ShouldBeEmpty();

        // The at-save recount (#6035) goes through the same where clause as the read, so leaving the skipped
        // event out of the read must not look like an event that went missing.
        boundary.AppendOne(session.Events.BuildEvent(new AssignmentSubmitted("good", 10)).WithTag(course));
        await session.SaveChangesAsync();
    }
}
