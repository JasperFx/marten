#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public record EnrollmentStudentId(Guid Value);

public record EnrollmentCourseId(Guid Value);

public record EnrollmentUnregisteredId(Guid Value);

#region sample_dcb_tag_members
public record StudentEnrolledInCourse(
    [property: DcbTag] EnrollmentStudentId Student,
    [property: DcbTag] EnrollmentCourseId Course,
    string Note);
#endregion

/// <summary>
///     #6225 / jasperfx#1342. <c>[DcbTag]</c> members reach Marten's tag storage wherever an event is built, in both
///     storage modes and through a bulk insert, which the shared <c>DcbTagAttributeCompliance</c> suite can't see.
///     And #6226: an explicit tag of an unregistered type is refused instead of silently dropped on write.
/// </summary>
[Collection("OneOffs")]
public class dcb_tag_members_across_storage_modes: OneOffConfigurationsContext
{
    private void configureStore(DcbStorageMode mode)
    {
        StoreOptions(opts =>
        {
            opts.Events.StreamIdentity = StreamIdentity.AsGuid;
            opts.Events.DcbStorageMode = mode;
            opts.Events.RegisterTagType<EnrollmentStudentId>("enr_student");
            opts.Events.RegisterTagType<EnrollmentCourseId>("enr_course");
        });
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task dcb_tag_members_tag_an_ordinary_append(DcbStorageMode mode)
    {
        configureStore(mode);

        var student = new EnrollmentStudentId(Guid.NewGuid());
        var course = new EnrollmentCourseId(Guid.NewGuid());

        theSession.Events.StartStream(Guid.NewGuid(), new StudentEnrolledInCourse(student, course, "first"));
        await theSession.SaveChangesAsync();

        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(student))).Count.ShouldBe(1);
        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(course))).Count.ShouldBe(1);
    }

    // Both modes since #6231: before it, a bulk insert in TagTables mode wrote no tag rows at all
    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task dcb_tag_members_survive_a_bulk_insert(DcbStorageMode mode)
    {
        configureStore(mode);

        var student = new EnrollmentStudentId(Guid.NewGuid());
        var course = new EnrollmentCourseId(Guid.NewGuid());
        var action = StreamAction.Start(theStore.Events, Guid.NewGuid(), new StudentEnrolledInCourse(student, course, "bulk"));

        await theStore.BulkInsertEventsAsync(new List<StreamAction> { action });

        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(student))).Count.ShouldBe(1);
        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(course))).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task an_explicit_tag_of_an_unregistered_type_is_refused_rather_than_dropped(DcbStorageMode mode)
    {
        configureStore(mode);

        var tagged = theSession.Events.BuildEvent(new UnrelatedThingHappened("tagged by hand"));
        tagged.WithTag(new EnrollmentUnregisteredId(Guid.NewGuid()));

        // Before #6226 this saved without complaint and the tag was never written
        var ex = Should.Throw<InvalidOperationException>(() => theSession.Events.StartStream(Guid.NewGuid(), tagged));
        ex.Message.ShouldContain(nameof(EnrollmentUnregisteredId));
        ex.Message.ShouldContain("RegisterTagType");

        await Task.CompletedTask;
    }
}
