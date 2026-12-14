#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Events.Dcb;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public class Bug6310Note
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
}

/// <summary>
/// #6310: the read-only DCB tag queries in the batch API, <c>QueryByTags</c> and <c>AggregateByTags&lt;T&gt;</c>.
/// They read what the session's <c>QueryByTagsAsync</c> and <c>AggregateByTagsAsync</c> read, in one round trip with
/// the batch's other reads, from a query session too, and, unlike <c>FetchForWritingByTags</c>, they add nothing for
/// SaveChangesAsync to check.
/// </summary>
[Collection("OneOffs")]
public class dcb_tag_queries_in_a_batch: OneOffConfigurationsContext
{
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";

    private void ConfigureStore(DcbStorageMode mode = DcbStorageMode.TagTables,
        TenancyStyle tenancy = TenancyStyle.Single)
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = tenancy;
            opts.Events.DcbStorageMode = mode;

            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.AddEventType<AssignmentSubmitted>();
            opts.Events.AddEventType<StudentDropped>();

            opts.Events.RegisterTagType<StudentId>("student")
                .ForAggregate<StudentCourseEnrollment>();
            opts.Events.RegisterTagType<CourseId>("course")
                .ForAggregate<StudentCourseEnrollment>();

            opts.Projections.LiveStreamAggregation<StudentCourseEnrollment>();
        });
    }

    private async Task AppendOnTwoStreams(StudentId studentId, CourseId courseId, string studentName,
        string assignment, string? tenantId = null)
    {
        await using var session = tenantId == null
            ? theStore.LightweightSession()
            : theStore.LightweightSession(tenantId);

        var enrolled = session.Events.BuildEvent(new StudentEnrolled(studentName, "Math"));
        enrolled.WithTag(studentId, courseId);
        session.Events.Append(Guid.NewGuid(), enrolled);

        var submitted = session.Events.BuildEvent(new AssignmentSubmitted(assignment, 90));
        submitted.WithTag(studentId, courseId);
        session.Events.Append(Guid.NewGuid(), submitted);

        await session.SaveChangesAsync();
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task query_and_aggregate_by_tags_in_a_query_session_batch(DcbStorageMode mode)
    {
        ConfigureStore(mode);
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        await AppendOnTwoStreams(studentId, courseId, "Alice", "HW1");

        var note = new Bug6310Note { Id = Guid.NewGuid(), Text = "batched with the tag reads" };
        theSession.Store(note);
        await theSession.SaveChangesAsync();

        await using IQuerySession query = theStore.QuerySession();
        var batch = query.CreateBatchQuery();
        var loaded = batch.Load<Bug6310Note>(note.Id);
        var queried = batch.Events.QueryByTags(new EventTagQuery().Or<StudentId>(studentId));
        var aggregated = batch.Events.AggregateByTags<StudentCourseEnrollment>(
            new EventTagQuery().Or<StudentId>(studentId).Or<CourseId>(courseId));
        var missing = batch.Events.AggregateByTags<StudentCourseEnrollment>(
            new EventTagQuery().Or<StudentId>(new StudentId(Guid.NewGuid())));
        await batch.Execute();

        (await loaded)!.Text.ShouldBe(note.Text);

        var events = await queried;
        events.Count.ShouldBe(2);
        events[0].Data.ShouldBeOfType<StudentEnrolled>().StudentName.ShouldBe("Alice");
        events[1].Data.ShouldBeOfType<AssignmentSubmitted>().AssignmentName.ShouldBe("HW1");
        events[0].StreamId.ShouldNotBe(events[1].StreamId);

        // The same events, in the same order, as the session's own read
        var direct = await query.Events.QueryByTagsAsync(new EventTagQuery().Or<StudentId>(studentId));
        events.Select(x => x.Sequence).ShouldBe(direct.Select(x => x.Sequence));

        var enrollment = await aggregated;
        enrollment.ShouldNotBeNull();
        enrollment.StudentName.ShouldBe("Alice");
        enrollment.Assignments.ShouldBe(["HW1"]);

        (await missing).ShouldBeNull();
    }

    [Fact]
    public async Task batched_tag_queries_are_isolated_by_tenant()
    {
        ConfigureStore(tenancy: TenancyStyle.Conjoined);
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        await AppendOnTwoStreams(studentId, courseId, "Alice", "HW-A", TenantA);
        await AppendOnTwoStreams(studentId, courseId, "Bob", "HW-B", TenantB);

        var tagQuery = new EventTagQuery().Or<StudentId>(studentId);

        await using IQuerySession queryA = theStore.QuerySession(TenantA);
        var batchA = queryA.CreateBatchQuery();
        var eventsA = batchA.Events.QueryByTags(tagQuery);
        await batchA.Execute();
        (await eventsA).Count.ShouldBe(2);
        (await eventsA)[0].Data.ShouldBeOfType<StudentEnrolled>().StudentName.ShouldBe("Alice");

        await using IQuerySession queryB = theStore.QuerySession(TenantB);
        var batchB = queryB.CreateBatchQuery();
        var enrollmentB = batchB.Events.AggregateByTags<StudentCourseEnrollment>(tagQuery);
        await batchB.Execute();
        (await enrollmentB)!.StudentName.ShouldBe("Bob");
        (await enrollmentB)!.Assignments.ShouldBe(["HW-B"]);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task a_batched_aggregate_by_tags_adds_no_boundary_check_to_the_save(DcbStorageMode mode)
    {
        ConfigureStore(mode);
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        await AppendOnTwoStreams(studentId, courseId, "Alice", "HW1");

        var tagQuery = new EventTagQuery().Or<StudentId>(studentId);

        await using var session = theStore.LightweightSession();
        var batch = session.CreateBatchQuery();
        var enrollment = batch.Events.AggregateByTags<StudentCourseEnrollment>(tagQuery);
        await batch.Execute();
        (await enrollment)!.Assignments.ShouldBe(["HW1"]);

        // Another session appends under the same tag after the read
        await AppendOnTwoStreams(studentId, courseId, "Alice", "HW2");

        // A FetchForWritingByTags read would fail this save with DcbConcurrencyException
        var submitted = session.Events.BuildEvent(new AssignmentSubmitted("HW3", 80));
        submitted.WithTag(studentId, courseId);
        session.Events.Append(Guid.NewGuid(), submitted);
        await session.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.Events.AggregateByTagsAsync<StudentCourseEnrollment>(tagQuery))!.Assignments
            .ShouldBe(["HW1", "HW2", "HW3"]);
    }

    [Fact]
    public async Task a_batched_tag_query_needs_a_condition()
    {
        ConfigureStore();

        await using IQuerySession query = theStore.QuerySession();
        var batch = query.CreateBatchQuery();
        Should.Throw<ArgumentException>(() => batch.Events.QueryByTags(new EventTagQuery()));
        Should.Throw<ArgumentException>(() =>
            batch.Events.AggregateByTags<StudentCourseEnrollment>(new EventTagQuery()));
    }
}
