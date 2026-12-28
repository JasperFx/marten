#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
///     #6485: with single tenanted events, two sessions opened for different tenant ids read the same events
///     through a DCB boundary, but the <c>mt_dcb_tag_version</c> rows were keyed by the session's tenant, so
///     neither saw the other's append and both committed. Every version row is now <c>*DEFAULT*</c>'s unless the
///     events are conjoined. Rows a store wrote before the change, under other tenant ids, are no longer read.
/// </summary>
[Collection("OneOffs")]
public class Bug_6485_single_event_tenancy_boundaries_across_tenant_ids: OneOffConfigurationsContext
{
    private const string Red = "red";
    private const string Blue = "blue";

    private void configure(DcbStorageMode storageMode)
    {
        StoreOptions(opts =>
        {
            // Single tenanted events, the default, opened with tenant ids as an application with conjoined
            // documents would
            opts.Events.TenancyStyle = TenancyStyle.Single;
            opts.Events.DcbStorageMode = storageMode;

            opts.Events.AddEventType<StudentEnrolled>();

            opts.Events.RegisterTagType<StudentId>("student").ForAggregate<StudentCourseEnrollment>();
            opts.Events.RegisterTagType<CourseId>("course").ForAggregate<StudentCourseEnrollment>();

            opts.Projections.LiveStreamAggregation<StudentCourseEnrollment>();

            // A conflict must fail, not commit on a retry
            opts.ConfigureWritePolly(_ => { });
        });
    }

    // A boundary appends to the stream of the first tag with an aggregate type, so each event carries its own
    // student first: every append goes to a stream of its own. Two tenant ids appending to one stream are refused
    // by the stream's own tenant check before the DCB check is reached.
    private static IEvent seatTaken(IDocumentSession session, CourseId course)
    {
        var evt = session.Events.BuildEvent(new StudentEnrolled("Someone", "Math"));
        evt.WithTag(new StudentId(Guid.NewGuid()), course);
        return evt;
    }

    private async Task<int> eventsTagged(CourseId course)
    {
        await using var query = theStore.QuerySession();
        return (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(course))).Count;
    }

    private async Task<int> executeAsync(string sql)
    {
        await using var conn = theStore.Storage.Database.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteNonQueryAsync();
    }

    private async Task<List<string>> tenantsOfTheVersionRows(CourseId course)
    {
        await using var conn = theStore.Storage.Database.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select tenant_id from {SchemaName}.mt_dcb_tag_version where tag_table = 'course' and tag_value = '{course.Value}'";

        var tenants = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) tenants.Add(reader.GetString(0));
        return tenants;
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task sessions_of_two_tenant_ids_conflict_on_the_events_they_both_read(DcbStorageMode storageMode)
    {
        configure(storageMode);
        var course = new CourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        await using var red = theStore.LightweightSession(Red);
        await using var blue = theStore.LightweightSession(Blue);

        var redBoundary = await red.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);
        var blueBoundary = await blue.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);

        redBoundary.AppendOne(seatTaken(red, course));
        await red.SaveChangesAsync();

        blueBoundary.AppendOne(seatTaken(blue, course));
        await Should.ThrowAsync<DcbConcurrencyException>(() => blue.SaveChangesAsync());

        (await eventsTagged(course)).ShouldBe(1);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task an_append_from_another_tenant_id_breaks_the_boundary(DcbStorageMode storageMode)
    {
        configure(storageMode);
        var course = new CourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        await using var reader = theStore.LightweightSession(Red);
        var boundary = await reader.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);

        await using (var writer = theStore.LightweightSession(Blue))
        {
            writer.Events.StartStream(Guid.NewGuid(), seatTaken(writer, course));
            await writer.SaveChangesAsync();
        }

        boundary.AppendOne(seatTaken(reader, course));
        await Should.ThrowAsync<DcbConcurrencyException>(() => reader.SaveChangesAsync());
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task the_version_rows_are_the_default_tenants(DcbStorageMode storageMode)
    {
        configure(storageMode);
        var course = new CourseId(Guid.NewGuid());

        await using (var writer = theStore.LightweightSession(Red))
        {
            writer.Events.StartStream(Guid.NewGuid(), seatTaken(writer, course));
            await writer.SaveChangesAsync();
        }

        await using (var writer = theStore.LightweightSession())
        {
            writer.ForTenant(Blue).Events.StartStream(Guid.NewGuid(), seatTaken(writer, course));
            await writer.SaveChangesAsync();
        }

        (await tenantsOfTheVersionRows(course)).ShouldBe([StorageConstants.DefaultTenantId]);
    }

    /// <summary>
    ///     A store written before #6485 keeps its rows under the tenant id of the session that appended. A boundary
    ///     reads no <c>*DEFAULT*</c> row for the tag and captures "no row". An append from this release creates that
    ///     row, so the boundary's save conflicts. An append from a node still on the previous release moves only its
    ///     own tenant id's row, and is not seen: that is the rolling deployment cost of #6485.
    /// </summary>
    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task a_boundary_over_rows_left_under_another_tenant_id_still_catches_an_append(
        DcbStorageMode storageMode)
    {
        configure(storageMode);
        var course = new CourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        await using (var writer = theStore.LightweightSession(Red))
        {
            writer.Events.StartStream(Guid.NewGuid(), seatTaken(writer, course));
            await writer.SaveChangesAsync();
        }

        // What the previous release left: the rows under the session's tenant id
        (await executeAsync($"update {SchemaName}.mt_dcb_tag_version set tenant_id = '{Red}'")).ShouldBeGreaterThan(0);

        await using var reader = theStore.LightweightSession(Blue);
        var boundary = await reader.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);
        boundary.Events.Count.ShouldBe(1);

        await using (var writer = theStore.LightweightSession(Red))
        {
            writer.Events.StartStream(Guid.NewGuid(), seatTaken(writer, course));
            await writer.SaveChangesAsync();
        }

        boundary.AppendOne(seatTaken(reader, course));
        await Should.ThrowAsync<DcbConcurrencyException>(() => reader.SaveChangesAsync());

        (await eventsTagged(course)).ShouldBe(2);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task a_boundary_over_rows_left_under_another_tenant_id_commits_when_nothing_changed(
        DcbStorageMode storageMode)
    {
        configure(storageMode);
        var course = new CourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        await using (var writer = theStore.LightweightSession(Red))
        {
            writer.Events.StartStream(Guid.NewGuid(), seatTaken(writer, course));
            await writer.SaveChangesAsync();
        }

        await executeAsync($"update {SchemaName}.mt_dcb_tag_version set tenant_id = '{Red}'");

        await using (var reader = theStore.LightweightSession(Blue))
        {
            var boundary = await reader.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);
            boundary.AppendOne(seatTaken(reader, course));
            await reader.SaveChangesAsync();
        }

        (await eventsTagged(course)).ShouldBe(2);
        (await tenantsOfTheVersionRows(course)).ShouldBe([StorageConstants.DefaultTenantId, Red], ignoreOrder: true);
    }
}
