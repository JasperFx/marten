#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
/// marten#6303: which stream <c>IEventBoundary.AppendOne</c> writes to, as docs/events/dcb.md#tag-routing
/// describes it. With <c>ForAggregate</c>, the first tag that names an aggregate is the stream; without it, each
/// event starts a stream of its own, and the tag reads work the same either way.
/// </summary>
[Collection("OneOffs")]
public class dcb_boundary_append_stream_routing: OneOffConfigurationsContext
{
    private void configure(bool forAggregate)
    {
        StoreOptions(opts =>
        {
            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.AddEventType<AssignmentSubmitted>();

            if (forAggregate)
            {
                opts.Events.RegisterTagType<StudentId>("student").ForAggregate<StudentCourseEnrollment>();
            }
            else
            {
                opts.Events.RegisterTagType<StudentId>("student");
            }

            opts.Events.RegisterTagType<CourseId>("course");
        });
    }

    private async Task appendTwoThroughBoundariesAsync(StudentId student, CourseId course)
    {
        foreach (var assignment in new[] { "HW1", "HW2" })
        {
            await using var session = theStore.LightweightSession();
            var boundary = await session.Events.FetchForWritingByTags<StudentCourseEnrollment>(
                new EventTagQuery().Or<StudentId>(student));

            var submitted = session.Events.BuildEvent(new AssignmentSubmitted(assignment, 90));

            // The course tag comes first and names no aggregate, so it is passed over
            submitted.WithTag(course, student);
            boundary.AppendOne(submitted);

            await session.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task with_for_aggregate_the_tag_value_is_the_stream()
    {
        configure(forAggregate: true);

        var student = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());
        await appendTwoThroughBoundariesAsync(student, course);

        await using var query = theStore.QuerySession();
        var events = await query.Events.QueryByTagsAsync(new EventTagQuery().Or<StudentId>(student));

        events.Count.ShouldBe(2);
        events.ShouldAllBe(x => x.StreamId == student.Value);

        var stream = await query.Events.FetchStreamStateAsync(student.Value);
        stream.ShouldNotBeNull();
        stream.Version.ShouldBe(2);
        stream.AggregateType.ShouldBe(typeof(StudentCourseEnrollment));
    }

    [Fact]
    public async Task without_for_aggregate_each_event_gets_its_own_stream_and_tag_reads_still_work()
    {
        configure(forAggregate: false);

        var student = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());
        await appendTwoThroughBoundariesAsync(student, course);

        await using var query = theStore.QuerySession();
        var events = await query.Events.QueryByTagsAsync(new EventTagQuery().Or<StudentId>(student));

        events.Count.ShouldBe(2);
        events.Select(x => x.StreamId).Distinct().Count().ShouldBe(2);
        events.ShouldAllBe(x => x.StreamId != student.Value && x.Version == 1);

        // ForAggregate isn't needed to read or decide by tags
        var aggregate = await query.Events.AggregateByTagsAsync<StudentCourseEnrollment>(
            new EventTagQuery().Or<StudentId>(student));
        aggregate.ShouldNotBeNull();
        aggregate.Assignments.ShouldBe(["HW1", "HW2"]);
    }
}
