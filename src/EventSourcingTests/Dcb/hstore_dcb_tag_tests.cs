#nullable enable
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Events;
using Marten.Events.Dcb;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
/// The query, aggregation, fetch-for-writing and consistency scenarios this class used to mirror under
/// <see cref="DcbStorageMode.HStore"/> now run in the shared <c>DcbTagQueryAndConsistencyCompliance</c> suite over the
/// HStore fixture (<c>hstore_dcb_tag_query_and_consistency_compliance</c>). What is left is the Marten schema check.
/// </summary>
[Collection("OneOffs")]
public class hstore_dcb_tag_tests: OneOffConfigurationsContext, IAsyncLifetime
{
    private void ConfigureStore()
    {
        StoreOptions(opts =>
        {
            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.AddEventType<AssignmentSubmitted>();
            opts.Events.AddEventType<StudentDropped>();
            opts.Events.AddEventType<StudentGraded>();

            // Opt into HStore-backed DCB tag storage.
            opts.Events.DcbStorageMode = DcbStorageMode.HStore;

            opts.Events.RegisterTagType<StudentId>("student")
                .ForAggregate<StudentCourseEnrollment>();
            opts.Events.RegisterTagType<CourseId>("course")
                .ForAggregate<StudentCourseEnrollment>();

            opts.Projections.LiveStreamAggregation<StudentCourseEnrollment>();
        });
    }

    public override ValueTask InitializeAsync()
    {
        ConfigureStore();
        return default;
    }

    public override ValueTask DisposeAsync() => base.DisposeAsync();

    [Fact]
    public async Task events_table_carries_hstore_tags_column_in_hstore_mode()
    {
        // Sanity check: confirm the schema actually applied HStore mode and the per-tag
        // tables are NOT created.
        await theStore.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent), default);

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "select count(*) from information_schema.columns where table_schema = @schema and table_name = 'mt_events' and column_name = 'tags'";
        cmd.Parameters.AddWithValue("schema", SchemaName);
        var count = (long)(await cmd.ExecuteScalarAsync())!;
        count.ShouldBe(1);

        await using var cmd2 = conn.CreateCommand();
        cmd2.CommandText =
            "select count(*) from information_schema.tables where table_schema = @schema and table_name like 'mt_event_tag_%'";
        cmd2.Parameters.AddWithValue("schema", SchemaName);
        var tagTableCount = (long)(await cmd2.ExecuteScalarAsync())!;
        tagTableCount.ShouldBe(0);
    }
}
