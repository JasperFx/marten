#nullable enable
using System;
using System.Linq;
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
///     #6486: under conjoined tenancy, the tags of events appended through <c>session.ForTenant(...)</c> belong to
///     the stream's tenant, not to the tenant of the session that saves. The tag operations used to read the tenant
///     from the session executing them, which is the parent's, so the select by event id found no row, the inserts
///     wrote rows under the parent's tenant, and the hstore update matched nothing. No exception either way.
/// </summary>
[Collection("OneOffs")]
public class Bug_6486_tags_appended_through_for_tenant: OneOffConfigurationsContext
{
    private const string Red = "red";

    private void configure(EventAppendMode appendMode, DcbStorageMode storageMode = DcbStorageMode.TagTables)
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.AppendMode = appendMode;
            opts.Events.DcbStorageMode = storageMode;

            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.AddEventType<AssignmentSubmitted>();

            opts.Events.RegisterTagType<StudentId>("student");
            opts.Events.RegisterTagType<CourseId>("course");
        });
    }

    private async Task<Guid> startStreamInRed()
    {
        await using var session = theStore.LightweightSession(Red);
        var streamId = session.Events.StartStream(new StudentEnrolled("Alice", "Math")).Id;
        await session.SaveChangesAsync();
        return streamId;
    }

    private async Task<int> eventsTaggedInRed<TTag>(TTag tag) where TTag : notnull
    {
        await using var query = theStore.QuerySession(Red);
        var events = await query.Events.QueryByTagsAsync(new EventTagQuery().Or(tag));
        return events.Count;
    }

    [Theory]
    [InlineData(EventAppendMode.QuickWithServerTimestamps, false)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps, true)]
    [InlineData(EventAppendMode.Quick, false)]
    [InlineData(EventAppendMode.Quick, true)]
    [InlineData(EventAppendMode.Rich, false)]
    [InlineData(EventAppendMode.Rich, true)]
    public async Task every_tag_of_one_type_is_stored_for_the_streams_tenant(EventAppendMode appendMode, bool startStream)
    {
        configure(appendMode);

        var first = new StudentId(Guid.NewGuid());
        var second = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());

        await using (var session = theStore.LightweightSession())
        {
            var evt = session.Events.BuildEvent(new AssignmentSubmitted("copied homework", 0));
            evt.WithTag(first, second, course);

            var red = session.ForTenant(Red);
            if (startStream)
            {
                red.Events.StartStream(Guid.NewGuid(), evt);
            }
            else
            {
                red.Events.Append(await startStreamInRed(), evt);
            }

            await session.SaveChangesAsync();
        }

        (await eventsTaggedInRed(first)).ShouldBe(1);
        (await eventsTaggedInRed(second)).ShouldBe(1);
        (await eventsTaggedInRed(course)).ShouldBe(1);

        // And no tag row was written under another tenant than its event's
        (await tagRowsUnderAnotherTenantThanTheirEvent("student")).ShouldBe(0);
        (await tagRowsUnderAnotherTenantThanTheirEvent("course")).ShouldBe(0);
    }

    [Theory]
    [InlineData(EventAppendMode.QuickWithServerTimestamps, false)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps, true)]
    [InlineData(EventAppendMode.Quick, false)]
    [InlineData(EventAppendMode.Quick, true)]
    [InlineData(EventAppendMode.Rich, false)]
    [InlineData(EventAppendMode.Rich, true)]
    public async Task hstore_tags_are_stored_on_the_streams_tenant_event(EventAppendMode appendMode, bool startStream)
    {
        configure(appendMode, DcbStorageMode.HStore);

        var student = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());

        await using (var session = theStore.LightweightSession())
        {
            var evt = session.Events.BuildEvent(new AssignmentSubmitted("homework", 10));
            evt.WithTag(student, course);

            var red = session.ForTenant(Red);
            if (startStream)
            {
                red.Events.StartStream(Guid.NewGuid(), evt);
            }
            else
            {
                red.Events.Append(await startStreamInRed(), evt);
            }

            await session.SaveChangesAsync();
        }

        (await eventsTaggedInRed(student)).ShouldBe(1);
        (await eventsTaggedInRed(course)).ShouldBe(1);
    }

    private async Task<long> tagRowsUnderAnotherTenantThanTheirEvent(string suffix)
    {
        await using var conn = theStore.Storage.Database.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select count(*) from {SchemaName}.mt_event_tag_{suffix} t join {SchemaName}.mt_events e on e.seq_id = t.seq_id where t.tenant_id <> e.tenant_id";
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
