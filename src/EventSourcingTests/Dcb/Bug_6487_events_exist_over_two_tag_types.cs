#nullable enable
using System;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten.Events;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
///     #6487: <c>EventsExistAsync</c> over conditions on two tag types finds an event that matches either, as
///     <c>QueryByTagsAsync</c> does. The tag table branch used to inner join every tag type's table, so an event with
///     no row in one of them was gone before the <c>or</c>.
/// </summary>
[Collection("OneOffs")]
public class Bug_6487_events_exist_over_two_tag_types: OneOffConfigurationsContext
{
    private void configure(DcbStorageMode storageMode, bool conjoined)
    {
        StoreOptions(opts =>
        {
            if (conjoined) opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.DcbStorageMode = storageMode;

            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.AddEventType<AssignmentSubmitted>();

            opts.Events.RegisterTagType<StudentId>("student");
            opts.Events.RegisterTagType<CourseId>("course");
        });
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables, false)]
    [InlineData(DcbStorageMode.TagTables, true)]
    [InlineData(DcbStorageMode.HStore, false)]
    [InlineData(DcbStorageMode.HStore, true)]
    public async Task an_event_matching_either_tag_type_exists(DcbStorageMode storageMode, bool conjoined)
    {
        configure(storageMode, conjoined);

        var student = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());

        // Tagged with a student and no course
        var evt = theSession.Events.BuildEvent(new StudentEnrolled("Alice", "Math"));
        evt.WithTag(student);
        theSession.Events.StartStream(Guid.NewGuid(), evt);
        await theSession.SaveChangesAsync();

        var either = new EventTagQuery().Or(student).Or(course);
        var courseFirst = new EventTagQuery().Or(course).Or(student);

        await using var query = theStore.QuerySession();
        (await query.Events.QueryByTagsAsync(either)).Count.ShouldBe(1);
        (await query.Events.EventsExistAsync(either)).ShouldBeTrue();
        (await query.Events.EventsExistAsync(courseFirst)).ShouldBeTrue();

        var batch = query.CreateBatchQuery();
        var batched = batch.Events.EventsExist(either);
        var batchedCourseFirst = batch.Events.EventsExist(courseFirst);
        await batch.Execute();
        (await batched).ShouldBeTrue();
        (await batchedCourseFirst).ShouldBeTrue();
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task the_event_type_of_a_condition_still_applies(DcbStorageMode storageMode)
    {
        configure(storageMode, false);

        var student = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());

        var evt = theSession.Events.BuildEvent(new StudentEnrolled("Alice", "Math"));
        evt.WithTag(student);
        theSession.Events.StartStream(Guid.NewGuid(), evt);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();

        (await query.Events.EventsExistAsync(new EventTagQuery()
                .Or<AssignmentSubmitted, StudentId>(student)
                .Or(course)))
            .ShouldBeFalse();

        (await query.Events.EventsExistAsync(new EventTagQuery()
                .Or<StudentEnrolled, StudentId>(student)
                .Or(course)))
            .ShouldBeTrue();
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task another_tenants_event_does_not_exist(DcbStorageMode storageMode)
    {
        configure(storageMode, true);

        var student = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());

        await using (var session = theStore.LightweightSession("red"))
        {
            var evt = session.Events.BuildEvent(new StudentEnrolled("Alice", "Math"));
            evt.WithTag(student);
            session.Events.StartStream(Guid.NewGuid(), evt);
            await session.SaveChangesAsync();
        }

        var either = new EventTagQuery().Or(student).Or(course);

        await using var blue = theStore.QuerySession("blue");
        (await blue.Events.EventsExistAsync(either)).ShouldBeFalse();

        await using var red = theStore.QuerySession("red");
        (await red.Events.EventsExistAsync(either)).ShouldBeTrue();
    }
}
