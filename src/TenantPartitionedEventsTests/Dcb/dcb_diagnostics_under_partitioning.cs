#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace TenantPartitionedEventsTests.Dcb;

/// <summary>
/// marten#6209, marten#6210 and jasperfx#1317 under <c>UseTenantPartitionedEvents</c>, in both DCB storage modes.
/// Every tenant draws seq_id from its own sequence here, so two tenants' events routinely share a sequence: the
/// conflict lookup, the tag hydration and the tag value listing each have to stay inside one tenant.
/// </summary>
public class dcb_diagnostics_under_partitioning
{
    private const string Tenant = "acme";
    private const string OtherTenant = "initech";

    private static async Task<DocumentStore> BuildStoreAsync(DcbStorageMode storageMode)
    {
        var schema = $"tp_dcbd_{Guid.NewGuid():N}".Substring(0, 30);
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            try { await conn.DropSchemaAsync(schema); } catch { }
        }

        var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = schema;
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.UseTenantPartitionedEvents = true;
            opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
            opts.Policies.AllDocumentsAreMultiTenanted();

            opts.Events.DcbStorageMode = storageMode;
            opts.Events.AddEventType<DcbReplayStudentEnrolled>();
            opts.Events.AddEventType<DcbReplayAssignmentSubmitted>();

            opts.Events.RegisterTagType<DcbReplayStudentId>("dcbr_student")
                .ForAggregate<DcbReplayStudentCourseEnrollment>();
            opts.Events.RegisterTagType<DcbReplayCourseId>("dcbr_course")
                .ForAggregate<DcbReplayStudentCourseEnrollment>();

            opts.Projections.LiveStreamAggregation<DcbReplayStudentCourseEnrollment>();
        });

        await store.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent));
        await store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, Tenant, OtherTenant);
        return store;
    }

    private static async Task<IEvent> AppendAsync(DocumentStore store, string tenant, object data,
        params object[] tags)
    {
        await using var session = store.LightweightSession(tenant);
        var @event = session.Events.BuildEvent(data);
        foreach (var tag in tags) @event.AddTag(new EventTag(tag.GetType(), tag));
        session.Events.StartStream(Guid.NewGuid(), @event);
        await session.SaveChangesAsync();
        return @event;
    }

    [Theory]
    [InlineData(DcbStorageMode.HStore)]
    [InlineData(DcbStorageMode.TagTables)]
    public async Task a_lost_boundary_names_its_own_tenants_conflicting_event(DcbStorageMode mode)
    {
        using var store = await BuildStoreAsync(mode);

        var student = new DcbReplayStudentId(Guid.NewGuid());
        var course = new DcbReplayCourseId(Guid.NewGuid());

        // Both tenants start their sequences together, so the two tenants' events below share sequence numbers
        await AppendAsync(store, Tenant, new DcbReplayStudentEnrolled("Alice", "Math"), student, course);
        await AppendAsync(store, OtherTenant, new DcbReplayStudentEnrolled("Other", "Math"), course);

        await using var session = store.LightweightSession(Tenant);
        var query = new EventTagQuery().Or<DcbReplayStudentId>(student).Or<DcbReplayCourseId>(course);
        var boundary = await session.Events.FetchForWritingByTags<DcbReplayStudentCourseEnrollment>(query);

        // The other tenant's course moves first, which is no conflict here; then this tenant's course moves
        await AppendAsync(store, OtherTenant, new DcbReplayStudentEnrolled("Other 2", "Math"), course);
        var conflicting = await AppendAsync(store, Tenant, new DcbReplayStudentEnrolled("Bob", "Math"),
            new DcbReplayStudentId(Guid.NewGuid()), course);

        var mine = session.Events.BuildEvent(new DcbReplayAssignmentSubmitted("HW1", 95));
        mine.AddTag(new EventTag(typeof(DcbReplayStudentId), student));
        boundary.AppendOne(mine);

        var violation = await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync());
        violation.ConflictingSequence.ShouldBe(conflicting.Sequence);
        violation.ConflictingEventType.ShouldBe("dcb_replay_student_enrolled");
        violation.ConflictingTags.ShouldBe([new EventTag(typeof(DcbReplayCourseId), course)]);
    }

    [Theory]
    [InlineData(DcbStorageMode.HStore)]
    [InlineData(DcbStorageMode.TagTables)]
    public async Task events_read_with_their_tags_carry_their_own_tenants_tags(DcbStorageMode mode)
    {
        using var store = await BuildStoreAsync(mode);

        var student = new DcbReplayStudentId(Guid.NewGuid());
        var course = new DcbReplayCourseId(Guid.NewGuid());
        var otherStudent = new DcbReplayStudentId(Guid.NewGuid());

        // Same sequence in each tenant, different tags
        var mine = await AppendAsync(store, Tenant, new DcbReplayStudentEnrolled("Alice", "Math"), student, course);
        var theirs = await AppendAsync(store, OtherTenant, new DcbReplayStudentEnrolled("Other", "Math"),
            otherStudent);
        theirs.Sequence.ShouldBe(mine.Sequence);

        await using var session = store.LightweightSession(Tenant);

        var byTags = await session.Events.QueryByTagsAsync(new EventTagQuery().Or<DcbReplayCourseId>(course), true);
        byTags.ShouldHaveSingleItem().Tags.ShouldBe(
            [new EventTag(typeof(DcbReplayStudentId), student), new EventTag(typeof(DcbReplayCourseId), course)],
            ignoreOrder: true);

        var page = await ((IReadOnlyEventStore)session.Events).QueryEventsAsync(new EventQuery { IncludeTags = true });
        page.Events.ShouldHaveSingleItem().Tags!.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(DcbStorageMode.HStore)]
    [InlineData(DcbStorageMode.TagTables)]
    public async Task a_tenant_lists_only_its_own_tag_values(DcbStorageMode mode)
    {
        using var store = await BuildStoreAsync(mode);

        var shared = new DcbReplayCourseId(Guid.NewGuid());
        var theirsOnly = new DcbReplayCourseId(Guid.NewGuid());

        await AppendAsync(store, Tenant, new DcbReplayStudentEnrolled("A", "x"), shared);
        await AppendAsync(store, OtherTenant, new DcbReplayStudentEnrolled("B", "x"), shared);
        await AppendAsync(store, OtherTenant, new DcbReplayStudentEnrolled("C", "x"), theirsOnly);

        var database = (IEventDatabase)store.Storage.Database;

        var mine = await database.FetchTagValuesAsync(new TagValueQuery("dcbr_course") { TenantId = Tenant });
        mine.Values.ShouldHaveSingleItem().Value.ShouldBe(shared.Value.ToString());
        mine.Values.Single().EventCount.ShouldBe(1);

        var everyone = await database.FetchTagValuesAsync(new TagValueQuery("dcbr_course"));
        everyone.Values.Count.ShouldBe(2);
        everyone.Values.Single(x => x.Value == shared.Value.ToString()).EventCount.ShouldBe(2);
    }
}
