#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
/// marten#6209, marten#6210 and jasperfx#1317 in every storage shape the shared compliance suites don't switch on:
/// HStore as well as TagTables, conjoined tenancy, and the per-event-type conflict scope. The compliance suites
/// (DcbTagQueryAndConsistencyCompliance, EventTagReadCompliance, TagValueListingCompliance) run TagTables only.
/// Per-tenant partitioning is covered in TenantPartitionedEventsTests.Dcb.dcb_diagnostics_under_partitioning.
/// </summary>
[Collection("OneOffs")]
public class dcb_diagnostics_across_storage_modes: OneOffConfigurationsContext
{
    private const string Tenant = "tenant-a";
    private const string OtherTenant = "tenant-b";

    private bool _conjoined;

    private void ConfigureStore(DcbStorageMode mode, bool conjoined,
        DcbConflictScope scope = DcbConflictScope.TagValue)
    {
        _conjoined = conjoined;

        StoreOptions(opts =>
        {
            opts.Events.DcbStorageMode = mode;
            opts.Events.DcbConflictScope = scope;
            if (conjoined)
            {
                opts.Events.TenancyStyle = TenancyStyle.Conjoined;
                opts.Policies.AllDocumentsAreMultiTenanted();
            }

            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.AddEventType<AssignmentSubmitted>();
            opts.Events.AddEventType<StudentDropped>();

            opts.Events.RegisterTagType<StudentId>("student").ForAggregate<StudentCourseEnrollment>();
            opts.Events.RegisterTagType<CourseId>("course").ForAggregate<StudentCourseEnrollment>();

            opts.Projections.LiveStreamAggregation<StudentCourseEnrollment>();
        });
    }

    private IDocumentSession Session(string tenant = Tenant)
        => _conjoined ? theStore.LightweightSession(tenant) : theStore.LightweightSession();

    private async Task<IEvent> AppendAsync(object data, string tenant = Tenant, params object[] tags)
    {
        await using var session = Session(tenant);
        var @event = session.Events.BuildEvent(data);
        foreach (var tag in tags) @event.AddTag(new EventTag(tag.GetType(), tag));
        session.Events.StartStream(Guid.NewGuid(), @event);
        await session.SaveChangesAsync();
        return @event;
    }

    public static TheoryData<DcbStorageMode, bool> Modes => new()
    {
        { DcbStorageMode.TagTables, false },
        { DcbStorageMode.TagTables, true },
        { DcbStorageMode.HStore, false },
        { DcbStorageMode.HStore, true }
    };

    // ------------------------------------------------------------------ marten#6209 / jasperfx#1316

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task a_lost_boundary_names_the_tag_that_moved_and_the_event_that_moved_it(DcbStorageMode mode,
        bool conjoined)
    {
        ConfigureStore(mode, conjoined);

        var student = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());
        await AppendAsync(new StudentEnrolled("Alice", "Math"), Tenant, student, course);

        await using var session = Session();
        var query = new EventTagQuery().Or<StudentId>(student).Or<CourseId>(course);
        var boundary = await session.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);

        // Only the course moves
        var conflicting = await AppendAsync(new StudentEnrolled("Bob", "Math"), Tenant,
            new StudentId(Guid.NewGuid()), course);

        var mine = session.Events.BuildEvent(new AssignmentSubmitted("HW1", 95));
        mine.AddTag(new EventTag(typeof(StudentId), student));
        boundary.AppendOne(mine);

        var violation = await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync());

        violation.LastSeenSequence.ShouldBe(boundary.LastSeenSequence);
        violation.ConflictingSequence.ShouldBe(conflicting.Sequence);
        violation.ConflictingEventType.ShouldBe("student_enrolled");
        violation.ConflictingTags.ShouldBe([new EventTag(typeof(CourseId), course)]);

        violation.Message.ShouldContain(course.Value.ToString());
        violation.Message.ShouldNotContain(student.Value.ToString());
        violation.Message.ShouldContain($"sequence {conflicting.Sequence}");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task another_tenants_append_is_never_named_as_the_conflict(DcbStorageMode mode, bool conjoined)
    {
        // Under conjoined tenancy the boundary only moves for its own tenant, and the conflicting event looked up
        // is that tenant's, even when another tenant appended a matching event first
        if (!conjoined) return;

        ConfigureStore(mode, conjoined);

        var course = new CourseId(Guid.NewGuid());
        await AppendAsync(new StudentEnrolled("Alice", "Math"), Tenant, course);

        await using var session = Session();
        var query = new EventTagQuery().Or<CourseId>(course);
        var boundary = await session.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);

        await AppendAsync(new StudentEnrolled("Other", "Math"), OtherTenant, course);
        var conflicting = await AppendAsync(new StudentEnrolled("Bob", "Math"), Tenant, course);

        var mine = session.Events.BuildEvent(new AssignmentSubmitted("HW1", 95));
        mine.AddTag(new EventTag(typeof(CourseId), course));
        boundary.AppendOne(mine);

        var violation = await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync());
        violation.ConflictingSequence.ShouldBe(conflicting.Sequence);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task scoped_by_event_type_names_the_event_of_that_type(DcbStorageMode mode)
    {
        ConfigureStore(mode, false, DcbConflictScope.TagValueAndEventType);

        var course = new CourseId(Guid.NewGuid());
        await AppendAsync(new StudentEnrolled("Alice", "Math"), Tenant, course);

        await using var session = Session();
        var query = new EventTagQuery().Or<StudentEnrolled, CourseId>(course);
        var boundary = await session.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);

        // An event of another type carrying the course doesn't move an event-type-scoped boundary...
        await AppendAsync(new AssignmentSubmitted("noise", 1), Tenant, course);
        // ...an enrollment does
        var conflicting = await AppendAsync(new StudentEnrolled("Bob", "Math"), Tenant, course);

        var mine = session.Events.BuildEvent(new StudentEnrolled("Carol", "Math"));
        mine.AddTag(new EventTag(typeof(CourseId), course));
        boundary.AppendOne(mine);

        var violation = await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync());
        violation.ConflictingSequence.ShouldBe(conflicting.Sequence);
        violation.ConflictingEventType.ShouldBe("student_enrolled");
        violation.ConflictingTags.ShouldBe([new EventTag(typeof(CourseId), course)]);
    }

    // ------------------------------------------------------------------ marten#6210 / jasperfx#1318

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task an_event_read_with_its_tags_carries_every_tag(DcbStorageMode mode, bool conjoined)
    {
        ConfigureStore(mode, conjoined);

        var student = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());
        var tagged = await AppendAsync(new StudentEnrolled("Alice", "Math"), Tenant, student, course);
        var untagged = await AppendAsync(new StudentDropped("moved"), Tenant);

        await using var session = Session();

        // Selected by one tag, carries both
        var byTags = await session.Events.QueryByTagsAsync(new EventTagQuery().Or<CourseId>(course), true);
        byTags.ShouldHaveSingleItem().Tags.ShouldBe(
            [new EventTag(typeof(StudentId), student), new EventTag(typeof(CourseId), course)], ignoreOrder: true);

        // Not asked, not read
        (await session.Events.QueryByTagsAsync(new EventTagQuery().Or<CourseId>(course), false))
            .ShouldHaveSingleItem().Tags.ShouldBeNull();

        var page = await ((IReadOnlyEventStore)session.Events).QueryEventsAsync(new EventQuery
        {
            SequenceFloor = tagged.Sequence,
            SequenceCeiling = untagged.Sequence,
            IncludeTags = true,
            PageSize = 10
        });

        page.Events.Single(x => x.Sequence == tagged.Sequence).Tags!.Count.ShouldBe(2);
        page.Events.Single(x => x.Sequence == untagged.Sequence).Tags.ShouldNotBeNull().ShouldBeEmpty();
    }

    // ------------------------------------------------------------------ jasperfx#1317

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task a_tag_type_lists_its_values_with_counts_and_pages(DcbStorageMode mode, bool conjoined)
    {
        ConfigureStore(mode, conjoined);

        var courses = Enumerable.Range(0, 3).Select(_ => new CourseId(Guid.NewGuid())).ToArray();
        var first = await AppendAsync(new StudentEnrolled("A", "x"), Tenant, courses[0]);
        var last = await AppendAsync(new StudentEnrolled("B", "x"), Tenant, courses[0]);
        await AppendAsync(new StudentEnrolled("C", "x"), Tenant, courses[1]);
        await AppendAsync(new StudentEnrolled("D", "x"), Tenant, courses[2]);

        // Another tenant's events count only when there are no tenants to tell apart
        await AppendAsync(new StudentEnrolled("E", "x"), OtherTenant, courses[2]);

        var database = (IEventDatabase)theStore.Storage.Database;
        var all = await database.FetchTagValuesAsync(new TagValueQuery("course") { TenantId = Tenant, PageSize = 2 });
        all.Values.Count.ShouldBe(2);
        all.NextAfter.ShouldNotBeNull();

        var rest = await database.FetchTagValuesAsync(new TagValueQuery("CourseId")
        {
            TenantId = Tenant, PageSize = 2, After = all.NextAfter
        });
        rest.Values.ShouldHaveSingleItem();
        rest.NextAfter.ShouldBeNull();

        var listed = all.Values.Concat(rest.Values).ToList();
        listed.Select(x => x.Value).ShouldBe(courses.Select(x => x.Value.ToString()), ignoreOrder: true);

        var busiest = listed.Single(x => x.Value == courses[0].Value.ToString());
        busiest.EventCount.ShouldBe(2);
        busiest.FirstSequence.ShouldBe(first.Sequence);
        busiest.LastSequence.ShouldBe(last.Sequence);

        listed.Single(x => x.Value == courses[2].Value.ToString()).EventCount.ShouldBe(conjoined ? 1 : 2);

        var prefix = courses[1].Value.ToString()[..6].ToUpperInvariant();
        (await database.FetchTagValuesAsync(new TagValueQuery("course") { TenantId = Tenant, Prefix = prefix }))
            .Values.ShouldContain(x => x.Value == courses[1].Value.ToString());
    }
}
