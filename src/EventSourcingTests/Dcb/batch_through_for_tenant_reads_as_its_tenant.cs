#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public class ForTenantBatchDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>
///     Parity with polecat#1290: a batch created from <c>session.ForTenant(t)</c> reads as <c>t</c>, the same as the
///     view's direct reads, for documents, events and tags. Each fact reads through a batch of the view and, as the
///     control, through a batch of the parent, on a session whose own tenant is the other one.
/// </summary>
[Collection("OneOffs")]
public class batch_through_for_tenant_reads_as_its_tenant: OneOffConfigurationsContext
{
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";

    private void configure()
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Schema.For<ForTenantBatchDoc>().MultiTenanted();

            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.RegisterTagType<CourseId>("course").ForAggregate<StudentCourseEnrollment>();
            opts.Projections.LiveStreamAggregation<StudentCourseEnrollment>();
        });
    }

    [Fact]
    public async Task a_batched_document_load_query_and_exists_read_as_the_views_tenant()
    {
        configure();

        var id = Guid.NewGuid();
        await using (var writes = theStore.LightweightSession())
        {
            writes.ForTenant(TenantA).Store(new ForTenantBatchDoc { Id = id, Name = "A" });
            writes.ForTenant(TenantB).Store(new ForTenantBatchDoc { Id = id, Name = "B" });
            await writes.SaveChangesAsync();
        }

        await using var session = theStore.LightweightSession(TenantA);

        var theirs = session.ForTenant(TenantB).CreateBatchQuery();
        var theirLoad = theirs.Load<ForTenantBatchDoc>(id);
        var theirQuery = theirs.Query<ForTenantBatchDoc>().Where(x => x.Id == id).ToList();
        var theirExists = theirs.CheckExists<ForTenantBatchDoc>(id);
        await theirs.Execute();

        (await theirLoad).ShouldNotBeNull().Name.ShouldBe("B");
        (await theirQuery).ShouldHaveSingleItem().Name.ShouldBe("B");
        (await theirExists).ShouldBeTrue();

        // The control: the parent's own batch still reads the parent's tenant
        var mine = session.CreateBatchQuery();
        var myLoad = mine.Load<ForTenantBatchDoc>(id);
        var myQuery = mine.Query<ForTenantBatchDoc>().Where(x => x.Id == id).ToList();
        await mine.Execute();

        (await myLoad).ShouldNotBeNull().Name.ShouldBe("A");
        (await myQuery).ShouldHaveSingleItem().Name.ShouldBe("A");
    }

    [Fact]
    public async Task a_batched_document_load_through_a_query_sessions_for_tenant_reads_as_the_views_tenant()
    {
        configure();

        var id = Guid.NewGuid();
        await using (var writes = theStore.LightweightSession())
        {
            writes.ForTenant(TenantA).Store(new ForTenantBatchDoc { Id = id, Name = "A" });
            writes.ForTenant(TenantB).Store(new ForTenantBatchDoc { Id = id, Name = "B" });
            await writes.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession(TenantA);

        var theirs = query.ForTenant(TenantB).CreateBatchQuery();
        var theirLoad = theirs.Load<ForTenantBatchDoc>(id);
        var theirQuery = theirs.Query<ForTenantBatchDoc>().Where(x => x.Id == id).ToList();
        await theirs.Execute();

        (await theirLoad).ShouldNotBeNull().Name.ShouldBe("B");
        (await theirQuery).ShouldHaveSingleItem().Name.ShouldBe("B");

        // The control
        var mine = query.CreateBatchQuery();
        var myLoad = mine.Load<ForTenantBatchDoc>(id);
        await mine.Execute();

        (await myLoad).ShouldNotBeNull().Name.ShouldBe("A");
    }

    [Fact]
    public async Task batched_tag_and_stream_reads_read_as_the_views_tenant()
    {
        configure();

        var course = new CourseId(Guid.NewGuid());
        var theirStream = Guid.NewGuid();

        await using (var writes = theStore.LightweightSession())
        {
            var a = writes.ForTenant(TenantA);
            var ann = a.Events.BuildEvent(new StudentEnrolled("Ann", "Math"));
            ann.WithTag(course);
            a.Events.StartStream(Guid.NewGuid(), ann);

            var b = writes.ForTenant(TenantB);
            var bob = b.Events.BuildEvent(new StudentEnrolled("Bob", "Math"));
            bob.WithTag(course);
            var cat = b.Events.BuildEvent(new StudentEnrolled("Cat", "Math"));
            cat.WithTag(course);
            b.Events.StartStream(theirStream, bob, cat);

            await writes.SaveChangesAsync();
        }

        var query = new EventTagQuery().Or(course);

        await using var session = theStore.LightweightSession(TenantA);

        var theirs = session.ForTenant(TenantB).CreateBatchQuery();
        var theirTagged = theirs.Events.QueryByTags(query);
        var theirAggregate = theirs.Events.AggregateByTags<StudentCourseEnrollment>(query);
        var theirEvents = theirs.Events.FetchStream(theirStream);
        var theirState = theirs.Events.FetchStreamState(theirStream);
        var theirExist = theirs.Events.EventsExist(query);
        await theirs.Execute();

        (await theirTagged).Select(x => ((StudentEnrolled)x.Data).StudentName).ShouldBe(["Bob", "Cat"]);
        (await theirAggregate).ShouldNotBeNull();
        (await theirEvents).Count.ShouldBe(2);
        (await theirState).ShouldNotBeNull().Version.ShouldBe(2);
        (await theirExist).ShouldBeTrue();

        // The control: the parent's batch sees only its own tenant's event, and not the other tenant's stream
        var mine = session.CreateBatchQuery();
        var myTagged = mine.Events.QueryByTags(query);
        var myEvents = mine.Events.FetchStream(theirStream);
        await mine.Execute();

        (await myTagged).Select(x => ((StudentEnrolled)x.Data).StudentName).ShouldBe(["Ann"]);
        (await myEvents).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_boundary_fetched_in_a_batch_of_the_view_reads_and_appends_as_the_views_tenant()
    {
        configure();

        var course = new CourseId(Guid.NewGuid());

        await using (var writes = theStore.LightweightSession())
        {
            var a = writes.ForTenant(TenantA);
            var ann = a.Events.BuildEvent(new StudentEnrolled("Ann", "Math"));
            ann.WithTag(course);
            a.Events.StartStream(Guid.NewGuid(), ann);

            var b = writes.ForTenant(TenantB);
            var bob = b.Events.BuildEvent(new StudentEnrolled("Bob", "Math"));
            bob.WithTag(course);
            b.Events.StartStream(Guid.NewGuid(), bob);

            await writes.SaveChangesAsync();
        }

        var query = new EventTagQuery().Or(course);

        await using (var session = theStore.LightweightSession(TenantA))
        {
            var batch = session.ForTenant(TenantB).CreateBatchQuery();
            var boundaryTask = batch.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);
            await batch.Execute();

            var boundary = await boundaryTask;
            boundary.Events.Select(x => ((StudentEnrolled)x.Data).StudentName).ShouldBe(["Bob"]);

            var cat = session.Events.BuildEvent(new StudentEnrolled("Cat", "Math"));
            cat.WithTag(course);
            boundary.AppendOne(cat);
            await session.SaveChangesAsync();
        }

        await using var blue = theStore.QuerySession(TenantB);
        (await blue.Events.QueryByTagsAsync(query)).Select(x => ((StudentEnrolled)x.Data).StudentName)
            .ShouldBe(["Bob", "Cat"]);

        await using var red = theStore.QuerySession(TenantA);
        (await red.Events.QueryByTagsAsync(query)).Select(x => ((StudentEnrolled)x.Data).StudentName)
            .ShouldBe(["Ann"]);
    }
}
