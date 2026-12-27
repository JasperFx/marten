#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events.Tags;
using Marten.Events;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
///     #6497: under conjoined tenancy, <c>AssignTagWhere</c> issued through <c>session.ForTenant(t)</c> tags tenant
///     <c>t</c>'s events and moves tenant <c>t</c>'s tag versions. It used to read the tenant of the session that saves,
///     the parent's, so it tagged the parent tenant's events and moved its versions instead, the mistake #6492 fixed
///     for the other tag operations. The same stream id is used in both tenants so one where clause matches both.
/// </summary>
[Collection("OneOffs")]
public class Bug_6497_assign_tag_where_through_for_tenant: OneOffConfigurationsContext
{
    private const string Red = "red";
    private const string Parent = StorageConstants.DefaultTenantId;

    private void configure(DcbStorageMode storageMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.DcbStorageMode = storageMode;

            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.RegisterTagType<CourseId>("course");
        });
    }

    private async Task<Guid> startTheSameStreamInBothTenants()
    {
        var streamId = Guid.NewGuid();
        foreach (var tenant in new[] { Parent, Red })
        {
            await using var session = theStore.LightweightSession(tenant);
            session.Events.StartStream(streamId, new StudentEnrolled("Alice", "Math"));
            await session.SaveChangesAsync();
        }

        return streamId;
    }

    private async Task<int> eventsTaggedIn(string tenant, CourseId course)
    {
        await using var query = theStore.QuerySession(tenant);
        return (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(course))).Count;
    }

    private async Task<List<string>> tenantsOfTheTagVersions(CourseId course)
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
    public async Task assign_tag_where_through_for_tenant_tags_and_moves_the_versions_of_that_tenant(
        DcbStorageMode storageMode)
    {
        configure(storageMode);
        var streamId = await startTheSameStreamInBothTenants();
        var course = new CourseId(Guid.NewGuid());

        await using (var session = theStore.LightweightSession())
        {
            session.ForTenant(Red).Events.AssignTagWhere(x => x.StreamId == streamId, course);
            await session.SaveChangesAsync();
        }

        (await eventsTaggedIn(Red, course)).ShouldBe(1);
        (await eventsTaggedIn(Parent, course)).ShouldBe(0);
        (await tenantsOfTheTagVersions(course)).ShouldBe([Red]);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task assign_tag_where_on_the_parent_session_tags_and_moves_the_versions_of_the_parents_tenant(
        DcbStorageMode storageMode)
    {
        configure(storageMode);
        var streamId = await startTheSameStreamInBothTenants();
        var course = new CourseId(Guid.NewGuid());

        await using (var session = theStore.LightweightSession())
        {
            session.Events.AssignTagWhere(x => x.StreamId == streamId, course);
            await session.SaveChangesAsync();
        }

        (await eventsTaggedIn(Parent, course)).ShouldBe(1);
        (await eventsTaggedIn(Red, course)).ShouldBe(0);
        (await tenantsOfTheTagVersions(course)).ShouldBe([Parent]);
    }
}
