#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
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
///     #6484: under conjoined tenancy, a DCB boundary conflicts with an append that carries a tag it read, whether
///     the append, the fetch, or both go through <c>session.ForTenant(...)</c>. The <c>mt_dcb_tag_version</c> rows
///     used to be bumped and checked under the tenant of the session that saves, and a boundary fetched through
///     <c>ForTenant</c> was held on the nested session, which never queues its check.
/// </summary>
[Collection("OneOffs")]
public class Bug_6484_boundary_through_for_tenant: OneOffConfigurationsContext
{
    private const string Red = "red";
    private const string Blue = "blue";

    private void configure(DcbStorageMode storageMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.DcbStorageMode = storageMode;

            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.AddEventType<AssignmentSubmitted>();

            opts.Events.RegisterTagType<StudentId>("student").ForAggregate<StudentCourseEnrollment>();
            opts.Events.RegisterTagType<CourseId>("course").ForAggregate<StudentCourseEnrollment>();

            opts.Projections.LiveStreamAggregation<StudentCourseEnrollment>();

            // A conflict must fail, not commit on a retry
            opts.ConfigureWritePolly(_ => { });
        });
    }

    private static IEvent seatTaken(IDocumentSession session, CourseId course)
    {
        var evt = session.Events.BuildEvent(new StudentEnrolled("Someone", "Math"));
        evt.WithTag(course);
        return evt;
    }

    private async Task<int> eventsTaggedIn(string tenantId, CourseId course)
    {
        await using var query = theStore.QuerySession(tenantId);
        return (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(course))).Count;
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables, true)]
    [InlineData(DcbStorageMode.TagTables, false)]
    [InlineData(DcbStorageMode.HStore, true)]
    [InlineData(DcbStorageMode.HStore, false)]
    public async Task an_append_through_for_tenant_breaks_the_tenants_boundary(DcbStorageMode storageMode,
        bool writerUsesForTenant)
    {
        configure(storageMode);
        var course = new CourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        await using var reader = theStore.LightweightSession(Red);
        var boundary = await reader.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);
        boundary.Events.ShouldBeEmpty();

        // writerUsesForTenant == false is the control: a session opened for red
        await using (var writer = writerUsesForTenant ? theStore.LightweightSession() : theStore.LightweightSession(Red))
        {
            var operations = writerUsesForTenant ? writer.ForTenant(Red) : (IDocumentOperations)writer;
            operations.Events.StartStream(Guid.NewGuid(), seatTaken(writer, course));
            await writer.SaveChangesAsync();
        }

        boundary.AppendOne(seatTaken(reader, course));
        await Should.ThrowAsync<DcbConcurrencyException>(() => reader.SaveChangesAsync());

        (await eventsTaggedIn(Red, course)).ShouldBe(1);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables, true)]
    [InlineData(DcbStorageMode.TagTables, false)]
    [InlineData(DcbStorageMode.HStore, true)]
    [InlineData(DcbStorageMode.HStore, false)]
    public async Task boundaries_fetched_through_for_tenant_conflict(DcbStorageMode storageMode, bool fetchThroughForTenant)
    {
        configure(storageMode);
        var course = new CourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        // fetchThroughForTenant == false is the control: sessions opened for red
        await using var first = fetchThroughForTenant ? theStore.LightweightSession() : theStore.LightweightSession(Red);
        await using var second = fetchThroughForTenant ? theStore.LightweightSession() : theStore.LightweightSession(Red);

        var firstOps = fetchThroughForTenant ? first.ForTenant(Red) : (IDocumentOperations)first;
        var secondOps = fetchThroughForTenant ? second.ForTenant(Red) : (IDocumentOperations)second;

        var firstBoundary = await firstOps.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);
        var secondBoundary = await secondOps.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);

        secondBoundary.AppendOne(seatTaken(second, course));
        await second.SaveChangesAsync();

        firstBoundary.AppendOne(seatTaken(first, course));
        await Should.ThrowAsync<DcbConcurrencyException>(() => first.SaveChangesAsync());

        (await eventsTaggedIn(Red, course)).ShouldBe(1);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task an_append_for_another_tenant_does_not_break_the_boundary(DcbStorageMode storageMode)
    {
        configure(storageMode);
        var course = new CourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        await using var reader = theStore.LightweightSession();
        var boundary = await reader.ForTenant(Red).Events.FetchForWritingByTags<StudentCourseEnrollment>(query);

        // The same tag value under blue, and under the parent's own tenant, is a different boundary
        await using (var writer = theStore.LightweightSession())
        {
            writer.ForTenant(Blue).Events.StartStream(Guid.NewGuid(), seatTaken(writer, course));
            writer.Events.StartStream(Guid.NewGuid(), seatTaken(writer, course));
            await writer.SaveChangesAsync();
        }

        boundary.AppendOne(seatTaken(reader, course));
        await reader.SaveChangesAsync();

        (await eventsTaggedIn(Red, course)).ShouldBe(1);
        (await eventsTaggedIn(Blue, course)).ShouldBe(1);
    }

    [Fact]
    public async Task the_version_rows_are_the_streams_tenants()
    {
        configure(DcbStorageMode.TagTables);
        var course = new CourseId(Guid.NewGuid());

        await using (var writer = theStore.LightweightSession())
        {
            writer.ForTenant(Red).Events.StartStream(Guid.NewGuid(), seatTaken(writer, course));
            await writer.SaveChangesAsync();
        }

        await using var conn = theStore.Storage.Database.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select tenant_id from {SchemaName}.mt_dcb_tag_version where tag_table = 'course' and tag_value = '{course.Value}'";
        var tenants = new System.Collections.Generic.List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) tenants.Add(reader.GetString(0));
        }

        tenants.ShouldBe([Red]);
    }
}
