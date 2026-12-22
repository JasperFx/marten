#nullable enable
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Events;
using Marten.Events.Dcb;
using Marten.Storage;
using Marten.Testing.Harness;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
/// The schema facts of <see cref="conjoined_tenancy_dcb_tag_tests"/> for <see cref="DcbStorageMode.HStore"/>. The
/// per-tenant isolation of the HStore branches in <c>QueryEventStore.Dcb.BuildTagQuerySql</c>,
/// <c>EventsExistByTagsHandler</c>, <c>FetchForWritingByTagsHandler</c>, <c>DcbTagVersionAssertion</c> and
/// <c>SetEventTagsHstoreOperation</c> runs in the shared <c>DcbConjoinedTenancyCompliance</c> suite over the HStore
/// fixture (<c>hstore_dcb_conjoined_tenancy_compliance</c>).
/// </summary>
[Collection("OneOffs")]
public class hstore_conjoined_tenancy_dcb_tag_tests: OneOffConfigurationsContext
{
    private void ConfigureConjoinedStore()
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.DcbStorageMode = DcbStorageMode.HStore;

            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.AddEventType<AssignmentSubmitted>();
            opts.Events.AddEventType<StudentDropped>();
            opts.Events.AddEventType<StudentGraded>();

            opts.Events.RegisterTagType<StudentId>("student")
                .ForAggregate<StudentCourseEnrollment>();
            opts.Events.RegisterTagType<CourseId>("course")
                .ForAggregate<StudentCourseEnrollment>();

            opts.Projections.LiveStreamAggregation<StudentCourseEnrollment>();
        });
    }

    [Fact]
    public async Task can_create_schema_with_conjoined_tenancy_and_hstore_tags()
    {
        ConfigureConjoinedStore();

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task schema_is_idempotent_with_conjoined_tenancy_and_hstore_tags()
    {
        ConfigureConjoinedStore();

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var store2 = SeparateStore(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.DcbStorageMode = DcbStorageMode.HStore;
            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.RegisterTagType<StudentId>("student");
            opts.Events.RegisterTagType<CourseId>("course");
        });

        await store2.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task can_create_schema_with_conjoined_tenancy_archived_partitioning_and_hstore_tags()
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.UseArchivedStreamPartitioning = true;
            opts.Events.DcbStorageMode = DcbStorageMode.HStore;

            opts.Events.RegisterTagType<StudentId>("student");
            opts.Events.RegisterTagType<CourseId>("course");
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }
}
