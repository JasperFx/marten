#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

// Reuses the StudentId / CourseId tag types and the StudentEnrolled / AssignmentSubmitted events
// declared in dcb_tag_query_and_consistency_tests.cs (same namespace).
[Collection("OneOffs")]
public class dcb_tag_linq_where_tests: OneOffConfigurationsContext
{
    private void ConfigureStore(DcbStorageMode mode = DcbStorageMode.TagTables)
    {
        StoreOptions(opts =>
        {
            opts.Events.DcbStorageMode = mode;

            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.AddEventType<AssignmentSubmitted>();

            opts.Events.RegisterTagType<StudentId>("student");
            opts.Events.RegisterTagType<CourseId>("course");
        });
    }

    private async Task AppendTagged(Guid streamId, object eventData, params object[] tags)
    {
        var wrapped = theSession.Events.BuildEvent(eventData);
        wrapped.WithTag(tags);
        theSession.Events.Append(streamId, wrapped);
        await theSession.SaveChangesAsync();
    }

    // marten#6412: stays for the sample_dcb_has_tag_in_where docs snippet, and EventTypesAre, which DcbHasTagLinqCompliance does not use
    [Fact]
    public async Task has_tag_composes_with_a_normal_event_predicate_in_one_where()
    {
        ConfigureStore();

        var alice = new StudentId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        // Two events for Alice, both tagged with her StudentId, but of different event types.
        await AppendTagged(streamId, new StudentEnrolled("Alice", "Math"), alice);
        await AppendTagged(streamId, new AssignmentSubmitted("HW1", 95), alice);

        #region sample_dcb_has_tag_in_where
        // "Alice's events, but only the enrollments" — the tag predicate AND a normal event predicate.
        var events = await theSession.Events.QueryAllRawEvents()
            .Where(e => e.HasTag<StudentId>(alice) && e.EventTypesAre(typeof(StudentEnrolled)))
            .ToListAsync();
        #endregion

        events.Count.ShouldBe(1);
        events.Single().Data.ShouldBeOfType<StudentEnrolled>();
    }

    [Fact]
    public async Task has_tag_works_in_hstore_storage_mode()
    {
        ConfigureStore(DcbStorageMode.HStore);

        var alice = new StudentId(Guid.NewGuid());
        var bob = new StudentId(Guid.NewGuid());
        var math = new CourseId(Guid.NewGuid());

        await AppendTagged(Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), alice, math);
        await AppendTagged(Guid.NewGuid(), new StudentEnrolled("Bob", "Math"), bob);

        // Single tag against the hstore column.
        var byStudent = await theSession.Events.QueryAllRawEvents()
            .Where(e => e.HasTag<StudentId>(alice))
            .ToListAsync();
        byStudent.Count.ShouldBe(1);
        byStudent.Single().Data.ShouldBeOfType<StudentEnrolled>().StudentName.ShouldBe("Alice");

        // AND of two tags, both resolved against the same hstore column.
        var bothTags = await theSession.Events.QueryAllRawEvents()
            .Where(e => e.HasTag<StudentId>(alice) && e.HasTag<CourseId>(math))
            .ToListAsync();
        bothTags.Count.ShouldBe(1);
        bothTags.Single().Data.ShouldBeOfType<StudentEnrolled>().StudentName.ShouldBe("Alice");
    }
}
