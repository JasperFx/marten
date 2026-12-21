#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Events.Dcb;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public record Bug6231StudentId(Guid Value);

public record Bug6231CourseCode(string Value);

// Tagged by its [DcbTag] member
public record Bug6231Enrolled([property: DcbTag] Bug6231StudentId Student, string Course);

// Tagged by a TagWith rule, from a plain Guid
public record Bug6231Graded(Guid Student, int Grade);

// Tagged by hand, with WithTag
public record Bug6231Noted(string Text);

[BoundaryAggregate]
public class Bug6231Transcript
{
    public int Enrolled { get; set; }
    public int Graded { get; set; }
    public int Noted { get; set; }

    public void Apply(Bug6231Enrolled _) => Enrolled++;
    public void Apply(Bug6231Graded _) => Graded++;
    public void Apply(Bug6231Noted _) => Noted++;
}

/// <summary>
///     #6231: in the default <see cref="DcbStorageMode.TagTables" /> mode <c>BulkInsertEventsAsync</c> wrote no tag
///     rows at all, whatever the tags' source, so bulk-imported events were invisible to every tag query,
///     <c>AggregateByTagsAsync</c> and <c>FetchForWritingByTags</c>. And in both modes the import moved no
///     <c>mt_dcb_tag_version</c> row, so a boundary that read a tag before the import could still save over it.
/// </summary>
[Collection("OneOffs")]
public partial class dcb_tag_storage_regressions: OneOffConfigurationsContext
{
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";

    private void configure_6231(DcbStorageMode mode, TenancyStyle tenancy = TenancyStyle.Single,
        DcbConflictScope scope = DcbConflictScope.TagValue, bool archivedPartitioning = false)
    {
        StoreOptions(opts =>
        {
            opts.Events.StreamIdentity = StreamIdentity.AsGuid;
            opts.Events.DcbStorageMode = mode;
            opts.Events.TenancyStyle = tenancy;
            opts.Events.DcbConflictScope = scope;
            opts.Events.UseArchivedStreamPartitioning = archivedPartitioning;

            opts.Events.AddEventType<Bug6231Enrolled>();
            opts.Events.AddEventType<Bug6231Graded>();
            opts.Events.AddEventType<Bug6231Noted>();

            opts.Events.RegisterTagType<Bug6231StudentId>("bug6231_student");
            opts.Events.RegisterTagType<Bug6231CourseCode>("bug6231_course");

            opts.Events.TagWith<Bug6231Graded>(e => new Bug6231StudentId(e.Student));
        });
    }

    // One stream with one event from each tag source, all about the one student
    private StreamAction streamFor(Bug6231StudentId student, Bug6231CourseCode? course = null)
    {
        var noted = theStore.Events.BuildEvent(new Bug6231Noted("by hand"));
        noted.WithTag(student);
        if (course != null) noted.WithTag(course);

        return StreamAction.Start(Guid.NewGuid(),
            theStore.Events.BuildEvent(new Bug6231Enrolled(student, "Math")),
            theStore.Events.BuildEvent(new Bug6231Graded(student.Value, 90)),
            noted);
    }

    [Theory(DisplayName = "EventSourcingTests.Dcb.Bug_6231_bulk_insert_writes_dcb_tags.every_tag_source_is_found_by_a_tag_query_after_a_bulk_insert")]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task every_tag_source_is_found_by_a_tag_query_after_a_bulk_insert(DcbStorageMode mode)
    {
        configure_6231(mode);
        var student = new Bug6231StudentId(Guid.NewGuid());
        var course = new Bug6231CourseCode("course-" + Guid.NewGuid().ToString("N"));

        await theStore.BulkInsertEventsAsync(new List<StreamAction> { streamFor(student, course) });

        var found = await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(student));
        found.Select(x => x.Data.GetType()).OrderBy(x => x.Name)
            .ShouldBe([typeof(Bug6231Enrolled), typeof(Bug6231Graded), typeof(Bug6231Noted)]);

        var byCourse = await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(course));
        byCourse.Single().Data.ShouldBeOfType<Bug6231Noted>();

        (await theSession.Events.EventsExistAsync(new EventTagQuery().Or(student))).ShouldBeTrue();
    }

    [Theory(DisplayName = "EventSourcingTests.Dcb.Bug_6231_bulk_insert_writes_dcb_tags.tags_are_applied_to_an_event_the_store_did_not_build")]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task tags_are_applied_to_an_event_the_store_did_not_build(DcbStorageMode mode)
    {
        configure_6231(mode);
        var student = new Bug6231StudentId(Guid.NewGuid());

        // Built by hand, as a migration reading another system would: no BuildEvent, so nothing has applied the
        // [DcbTag] member or the rule yet
        var action = StreamAction.Start(Guid.NewGuid(),
            new Event<Bug6231Enrolled>(new Bug6231Enrolled(student, "Math")) { Id = Guid.NewGuid() },
            new Event<Bug6231Graded>(new Bug6231Graded(student.Value, 80)) { Id = Guid.NewGuid() });

        await theStore.BulkInsertEventsAsync(new List<StreamAction> { action });

        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(student))).Count.ShouldBe(2);
    }

    [Theory(DisplayName = "EventSourcingTests.Dcb.Bug_6231_bulk_insert_writes_dcb_tags.aggregate_by_tags_and_fetch_for_writing_by_tags_see_bulk_inserted_events")]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task aggregate_by_tags_and_fetch_for_writing_by_tags_see_bulk_inserted_events(DcbStorageMode mode)
    {
        configure_6231(mode);
        var student = new Bug6231StudentId(Guid.NewGuid());

        await theStore.BulkInsertEventsAsync(new List<StreamAction> { streamFor(student) });

        var query = new EventTagQuery().Or(student);

        var aggregate = await theSession.Events.AggregateByTagsAsync<Bug6231Transcript>(query);
        aggregate.ShouldNotBeNull();
        aggregate.Enrolled.ShouldBe(1);
        aggregate.Graded.ShouldBe(1);
        aggregate.Noted.ShouldBe(1);

        await using var session = theStore.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<Bug6231Transcript>(query);
        boundary.Aggregate.ShouldNotBeNull();
        boundary.Aggregate!.Enrolled.ShouldBe(1);
        boundary.Events.Count.ShouldBe(3);

        // And the boundary saves on top of the imported events
        boundary.AppendOne(new Bug6231Graded(student.Value, 95));
        await session.SaveChangesAsync();

        (await theSession.Events.QueryByTagsAsync(query)).Count.ShouldBe(4);
    }

    [Theory(DisplayName = "EventSourcingTests.Dcb.Bug_6231_bulk_insert_writes_dcb_tags.a_boundary_that_read_before_the_bulk_insert_conflicts_with_it")]
    [InlineData(DcbStorageMode.TagTables, DcbConflictScope.TagValue, false)]
    [InlineData(DcbStorageMode.HStore, DcbConflictScope.TagValue, false)]
    [InlineData(DcbStorageMode.TagTables, DcbConflictScope.TagValueAndEventType, true)]
    [InlineData(DcbStorageMode.HStore, DcbConflictScope.TagValueAndEventType, true)]
    public async Task a_boundary_that_read_before_the_bulk_insert_conflicts_with_it(DcbStorageMode mode,
        DcbConflictScope scope, bool byEventType)
    {
        configure_6231(mode, scope: scope);
        var student = new Bug6231StudentId(Guid.NewGuid());

        var query = new EventTagQuery().Or(student);
        if (byEventType) query = query.AndEventsOfType<Bug6231Graded>();

        await using var decision = theStore.LightweightSession();
        var boundary = await decision.Events.FetchForWritingByTags<Bug6231Transcript>(query);
        boundary.Aggregate.ShouldBeNull();

        // The import adds events the boundary decided without
        await theStore.BulkInsertEventsAsync(new List<StreamAction> { streamFor(student) });

        boundary.AppendOne(new Bug6231Graded(student.Value, 70));
        await Should.ThrowAsync<DcbConcurrencyException>(() => decision.SaveChangesAsync());
    }

    [Theory(DisplayName = "EventSourcingTests.Dcb.Bug_6231_bulk_insert_writes_dcb_tags.conjoined_tenancy_keeps_each_tenants_tags_to_itself")]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task conjoined_tenancy_keeps_each_tenants_tags_to_itself(DcbStorageMode mode)
    {
        configure_6231(mode, TenancyStyle.Conjoined);
        var student = new Bug6231StudentId(Guid.NewGuid());

        await theStore.BulkInsertEventsAsync(TenantA, new List<StreamAction> { streamFor(student) });
        await theStore.BulkInsertEventsAsync(TenantB,
            new List<StreamAction>
            {
                StreamAction.Start(Guid.NewGuid(), theStore.Events.BuildEvent(new Bug6231Enrolled(student, "Art")))
            });

        var query = new EventTagQuery().Or(student);

        await using var sessionA = theStore.LightweightSession(TenantA);
        (await sessionA.Events.QueryByTagsAsync(query)).Count.ShouldBe(3);
        var transcriptA = await sessionA.Events.AggregateByTagsAsync<Bug6231Transcript>(query);
        transcriptA!.Graded.ShouldBe(1);

        await using var sessionB = theStore.LightweightSession(TenantB);
        (await sessionB.Events.QueryByTagsAsync(query)).Count.ShouldBe(1);
        var boundaryB = await sessionB.Events.FetchForWritingByTags<Bug6231Transcript>(query);
        boundaryB.Aggregate!.Enrolled.ShouldBe(1);
        boundaryB.Aggregate.Graded.ShouldBe(0);

        // Each tenant's import moved its own version row
        (await scalarAsync(
                $"select count(*) from {SchemaName}.mt_dcb_tag_version where tag_value = '{student.Value}' and tenant_id in ('{TenantA}', '{TenantB}')"))
            .ShouldBe(2);
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6231_bulk_insert_writes_dcb_tags.archived_stream_partitioning_writes_the_tag_rows_too")]
    public async Task archived_stream_partitioning_writes_the_tag_rows_too()
    {
        configure_6231(DcbStorageMode.TagTables, archivedPartitioning: true);
        var student = new Bug6231StudentId(Guid.NewGuid());

        await theStore.BulkInsertEventsAsync(new List<StreamAction> { streamFor(student) });

        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(student))).Count.ShouldBe(3);
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6231_bulk_insert_writes_dcb_tags.the_same_tag_twice_on_one_event_is_one_row_and_two_values_of_one_type_are_two")]
    public async Task the_same_tag_twice_on_one_event_is_one_row_and_two_values_of_one_type_are_two()
    {
        configure_6231(DcbStorageMode.TagTables);
        var first = new Bug6231StudentId(Guid.NewGuid());
        var second = new Bug6231StudentId(Guid.NewGuid());

        var e = theStore.Events.BuildEvent(new Bug6231Noted("two students"));
        e.WithTag(first);
        e.WithTag(first);
        e.WithTag(second);

        await theStore.BulkInsertEventsAsync(new List<StreamAction> { StreamAction.Start(Guid.NewGuid(), e) });

        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(first))).Count.ShouldBe(1);
        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(second))).Count.ShouldBe(1);
        (await scalarAsync($"select count(*) from {SchemaName}.mt_event_tag_bug6231_student")).ShouldBe(2);
    }

    [Theory(DisplayName = "EventSourcingTests.Dcb.Bug_6231_bulk_insert_writes_dcb_tags.the_streaming_import_writes_the_tags_across_several_blocks")]
    [InlineData(DcbStorageMode.TagTables, BulkEventSequenceMode.AssignFromSequence)]
    [InlineData(DcbStorageMode.TagTables, BulkEventSequenceMode.PreserveSourceSequence)]
    [InlineData(DcbStorageMode.HStore, BulkEventSequenceMode.AssignFromSequence)]
    public async Task the_streaming_import_writes_the_tags_across_several_blocks(DcbStorageMode mode,
        BulkEventSequenceMode sequenceMode)
    {
        configure_6231(mode);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var students = Enumerable.Range(0, 5).Select(_ => new Bug6231StudentId(Guid.NewGuid())).ToArray();
        var streamId = Guid.NewGuid();

        IEvent eventFor(int index)
        {
            var e = new Event<Bug6231Enrolled>(new Bug6231Enrolled(students[index], "Math"))
            {
                Id = Guid.NewGuid(), StreamId = streamId, Version = index + 1, Sequence = index + 1
            };
            return e;
        }

        async IAsyncEnumerable<IEvent> ordered()
        {
            for (var i = 0; i < students.Length; i++) yield return eventFor(i);
            await Task.CompletedTask;
        }

        // batchSize 2 makes the import close and flush mid-stream
        await theStore.BulkInsertEventStreamAsync(StorageConstants.DefaultTenantId,
            new List<BulkEventStreamHeader> { new() { Id = streamId, Version = students.Length } }, ordered(),
            sequenceMode, batchSize: 2, cancellation: CancellationToken.None);

        foreach (var student in students)
        {
            (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(student))).Count.ShouldBe(1);
        }

        (await scalarAsync($"select count(*) from {SchemaName}.mt_dcb_tag_version where tag_table = 'bug6231_student'"))
            .ShouldBe(students.Length);
    }
}
