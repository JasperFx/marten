#nullable enable
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Events;
using Marten.Storage;
using Marten.Testing.Harness;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
/// The schema facts for DCB tags under conjoined tenancy. The tenant isolation of tag queries, EventsExist,
/// AggregateByTags, FetchForWritingByTags and the boundary's conflict check runs in the shared
/// <c>DcbConjoinedTenancyCompliance</c> suite (<c>dcb_conjoined_tenancy_compliance</c>).
/// </summary>
[Collection("OneOffs")]
public class conjoined_tenancy_dcb_tag_tests: OneOffConfigurationsContext
{
    private void ConfigureConjoinedStore()
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;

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
    public async Task can_create_schema_with_conjoined_tenancy_and_tag_types()
    {
        ConfigureConjoinedStore();

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task schema_is_idempotent_with_conjoined_tenancy_and_tag_types()
    {
        ConfigureConjoinedStore();

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var store2 = SeparateStore(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.RegisterTagType<StudentId>("student");
            opts.Events.RegisterTagType<CourseId>("course");
        });

        await store2.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task can_create_schema_with_conjoined_tenancy_archived_partitioning_and_tags()
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.UseArchivedStreamPartitioning = true;

            opts.Events.RegisterTagType<StudentId>("student");
            opts.Events.RegisterTagType<CourseId>("course");
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }
}
