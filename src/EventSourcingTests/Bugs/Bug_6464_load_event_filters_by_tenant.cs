using System;
using System.Linq;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using JasperFx;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
/// #6464: under conjoined tenancy Events.LoadAsync(eventId) and batch.Events.Load(id) read by event id
/// with no tenant filter, so a session loaded another tenant's event by id. They now apply the same
/// tenant filter as the other event reads.
/// </summary>
public class Bug_6464_load_event_filters_by_tenant: OneOffConfigurationsContext
{
    [Fact]
    public async Task load_by_id_only_reads_the_sessions_tenant()
    {
        StoreOptions(opts => opts.Events.TenancyStyle = TenancyStyle.Conjoined);

        var ct = TestContext.Current.CancellationToken;
        var redStream = Guid.NewGuid();
        var blueStream = Guid.NewGuid();
        var defaultStream = Guid.NewGuid();

        Guid redEventId, blueEventId, defaultEventId;
        await using (var red = theStore.LightweightSession("red"))
        {
            red.Events.StartStream(redStream, new AEvent());
            await red.SaveChangesAsync(ct);
            redEventId = (await red.Events.FetchStreamAsync(redStream, token: ct)).Single().Id;
        }

        await using (var blue = theStore.LightweightSession("blue"))
        {
            blue.Events.StartStream(blueStream, new AEvent());
            await blue.SaveChangesAsync(ct);
            blueEventId = (await blue.Events.FetchStreamAsync(blueStream, token: ct)).Single().Id;
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(defaultStream, new AEvent());
            await session.SaveChangesAsync(ct);
            defaultEventId = (await session.Events.FetchStreamAsync(defaultStream, token: ct)).Single().Id;
        }

        await using var redQuery = theStore.QuerySession("red");
        (await redQuery.Events.LoadAsync(redEventId, ct)).ShouldNotBeNull().TenantId.ShouldBe("red");
        (await redQuery.Events.LoadAsync<AEvent>(redEventId, ct)).ShouldNotBeNull().TenantId.ShouldBe("red");
        (await redQuery.Events.LoadAsync(blueEventId, ct)).ShouldBeNull();
        (await redQuery.Events.LoadAsync<AEvent>(blueEventId, ct)).ShouldBeNull();
        (await redQuery.Events.LoadAsync(defaultEventId, ct)).ShouldBeNull();

        await using var defaultQuery = theStore.QuerySession();
        (await defaultQuery.Events.LoadAsync(defaultEventId, ct)).ShouldNotBeNull().TenantId
            .ShouldBe(StorageConstants.DefaultTenantId);
        (await defaultQuery.Events.LoadAsync(redEventId, ct)).ShouldBeNull();

        var batch = redQuery.CreateBatchQuery();
        var redTask = batch.Events.Load(redEventId);
        var blueTask = batch.Events.Load(blueEventId);
        await batch.Execute(ct);

        (await redTask).ShouldNotBeNull().TenantId.ShouldBe("red");
        (await blueTask).ShouldBeNull();
    }
}
