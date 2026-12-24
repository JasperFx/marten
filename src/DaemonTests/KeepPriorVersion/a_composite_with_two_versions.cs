using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.Aggregations;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Exceptions;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: KeepPriorVersion() on a composite is about all of its members together
/// </summary>
public class a_composite_with_two_versions: CompositeContext
{
    private readonly Guid _order = Guid.NewGuid();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task every_member_runs_in_both_versions(bool tenants, bool partitioned)
    {
        void configure(StoreOptions opts)
        {
            if (!tenants) return;

            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Policies.AllDocumentsAreMultiTenanted();
            if (!partitioned) return;

            opts.Events.UseTenantPartitionedEvents = true;
            opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
        }

        string[] ids = tenants ? ["one", "two"] : [null];
        var orders = ids.Select(_ => Guid.NewGuid()).ToArray();

        StoreOptions(opts =>
        {
            configure(opts);
            Orders(opts, "release 1", 1);
        });

        if (partitioned) await theStore.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, ids);
        for (var i = 0; i < ids.Length; i++)
        {
            await using (var session = ids[i] == null ? theStore.LightweightSession() : theStore.LightweightSession(ids[i]))
            {
                session.Store(new Region { Id = "blue", Name = "North" });
                await session.SaveChangesAsync();
            }

            await Place(orders[i], "blue", 10 + i, ids[i]);
        }

        await CatchUp();

        NextRelease(opts =>
        {
            configure(opts);
            Orders(opts, "release 2", 2, p => p.KeepPriorVersion(1));
        });

        for (var i = 0; i < ids.Length; i++)
        {
            var served = await Read(orders[i], "blue", ids[i]);
            served.Order.By.ShouldBe("release 1");
            served.Detail.By.ShouldBe("release 1");
            served.Total.By.ShouldBe("release 1");

            await Should.ThrowAsync<ProjectionVersionNotReadyException>(() => Read(orders[i], "blue", ids[i], NewOrders));
        }

        await CatchUp();

        for (var i = 0; i < ids.Length; i++)
        {
            var served = await Read(orders[i], "blue", ids[i]);
            served.Total.By.ShouldBe("release 1");
            served.Total.Orders.ShouldHaveSingleItem().Value.ShouldBe(10 + i);

            // Made from the documents of its own version, in every stage
            var built = await Read(orders[i], "blue", ids[i], NewOrders);
            built.Order.By.ShouldBe("release 2");
            built.Detail.By.ShouldBe("release 2");
            built.Detail.OrderBy.ShouldBe("release 2");
            built.Detail.Region.ShouldBe("North");
            built.Total.By.ShouldBe("release 2");
            built.Total.DetailBy.ShouldBe("release 2");
            built.Total.Orders.ShouldHaveSingleItem().Value.ShouldBe(10 + i);
        }

        // Every member has progress of its own in each version, next to that of the composite
        var suffixes = partitioned ? ids.Select(x => ":" + x).ToArray() : [""];
        var names = (await Progress()).Select(x => x.Split('=')[0]).ToArray();
        foreach (var member in new[] { "Orders", "Order", "OrderDetail", "CustomerTotal" })
        {
            foreach (var suffix in suffixes)
            {
                names.ShouldContain($"{member}:All{suffix}");
                names.ShouldContain($"{member}:V2:All{suffix}");
            }
        }
    }

    [Fact]
    public async Task a_stage_reads_the_documents_of_its_own_version()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1));
        await Place(_order, "blue", 1);
        await CatchUp();

        // Something else runs in each version, so the difference stays visible for new events too
        NextRelease(opts => Orders(opts, "release 2", 2, p => p.KeepPriorVersion(1, prior =>
        {
            prior.Replace<OrderProjection>(new OrderProjection("prior"));
            prior.Replace<OrderDetailProjection>(new OrderDetailProjection("prior"));
            prior.Replace<CustomerTotalProjection>(new CustomerTotalProjection("prior"));
        })));
        await CatchUp();

        await Append(_order, new OrderChanged(2));
        await CatchUp();
        await Append(_order, new OrderChanged(3));
        await CatchUp();

        foreach (var (selectors, by) in new[]
                 {
                     (Array.Empty<Marten.Services.ProjectionVersionSelector>(), "prior"), ([NewOrders], "release 2")
                 })
        {
            var (order, detail, total) = await Read(_order, "blue", null, selectors);
            order.By.ShouldBe(by);
            order.Amount.ShouldBe(3);
            detail.By.ShouldBe(by);
            detail.OrderBy.ShouldBe(by);
            detail.LoadedOrderBy.ShouldBe(by);
            total.By.ShouldBe(by);
            total.DetailBy.ShouldBe(by);
            total.Orders[_order].ShouldBe(3);
        }
    }

    [Fact]
    public async Task only_the_prior_version_has_side_effects()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1));
        await Place(_order, "blue", 1);
        await CatchUp();

        var outbox = new RecordingMessageOutbox();
        NextRelease(opts =>
        {
            opts.Events.MessageOutbox = outbox;
            Orders(opts, "release 2", 2,
                p => p.KeepPriorVersion(1, prior => prior.Replace<OrderProjection>(new OrderProjection("prior"))));
        });

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(20.Seconds());
        outbox.Batches.SelectMany(x => x.Messages).ShouldBeEmpty();

        await Append(_order, new OrderChanged(2));
        await daemon.WaitForNonStaleData(20.Seconds());
        await daemon.StopAllAsync();

        outbox.Batches.SelectMany(x => x.Messages).Select(x => (OrderAnnounced)x.message)
            .ShouldHaveSingleItem().ShouldBe(new OrderAnnounced(_order, 2, "prior"));
    }

    [Fact]
    public async Task a_rebuild_is_of_the_new_version()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1));
        await Place(_order, "blue", 1);
        await CatchUp();

        NextRelease(opts => Orders(opts, "release 2", 2, p => p.KeepPriorVersion(1)));
        await CatchUp();

        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync("Orders", 30.Seconds(), CancellationToken.None);
        }

        (await Read(_order, "blue")).Total.By.ShouldBe("release 1");
        (await Read(_order, "blue", null, NewOrders)).Total.By.ShouldBe("release 2");

        await Append(_order, new OrderChanged(5));
        await CatchUp();
        (await Read(_order, "blue")).Total.Orders[_order].ShouldBe(5);
        (await Read(_order, "blue", null, NewOrders)).Total.Orders[_order].ShouldBe(5);
    }
}
