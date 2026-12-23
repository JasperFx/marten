using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: what a version leaves behind is removed when somebody asks for that, and never otherwise
/// </summary>
public class removing_a_retired_version: CompositeContext
{
    private readonly Guid _order = Guid.NewGuid();

    private ProjectionVersionCleanup theCleanup => ProjectionVersionCleanup.For(theStore, TimeSpan.Zero);

    private Task<string[]> tables() => List(
        $"select tablename from pg_tables where schemaname = '{SchemaName}' and tablename like 'mt_doc_%' and tablename !~ 'deadletter|region' and tablename not in (select c.relname from pg_class c where c.relispartition) order by 1");

    // Version 1 has a member that version 2 and 3 do not have, and a release that kept version 1 was deployed
    private async Task threeVersions(Action<StoreOptions> configure = null)
    {
        StoreOptions(opts =>
        {
            configure?.Invoke(opts);
            Orders(opts, "release 1", 1, p => p.Add(new OrderCountProjection("release 1")));
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        if (configure != null) await theStore.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "one", "two");
        await place("one");
        await CatchUp();

        for (uint version = 2; version < 4; version++)
        {
            var number = version;
            await Replace(opts =>
            {
                configure?.Invoke(opts);
                Orders(opts, "release " + number, number, p => p.KeepPriorVersion(number - 1, prior =>
                {
                    if (number == 2) prior.Add(new OrderCountProjection("still"));
                }));
            });
            await CatchUp();
        }

        await NothingRunsTheOneBefore(2);

        Task place(string tenant) => configure == null ? Place(_order, "blue", 1) : Place(_order, "blue", 1, tenant);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task everything_of_that_version_and_nothing_else(bool partitioned)
    {
        await threeVersions(!partitioned
            ? null
            : opts =>
            {
                opts.Events.TenancyStyle = TenancyStyle.Conjoined;
                opts.Policies.AllDocumentsAreMultiTenanted();
                opts.Policies.PartitionMultiTenantedDocumentsUsingMartenManagement("tenants");
                opts.Events.UseTenantPartitionedEvents = true;
                opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
            });

        await using (var session = theStore.LightweightSession())
        {
            foreach (var version in new uint?[] { null, 1, 2, 3 })
            {
                session.Store(new DeadLetterEvent
                {
                    Id = Guid.NewGuid(), ProjectionName = "OrderDetail", ShardName = "All", EventSequence = 1,
                    ProjectionVersion = version
                });
            }

            await session.SaveChangesAsync();
        }

        await List($"insert into {SchemaName}.mt_parked_identities (projection_name, projection_version, shard_key, tenant_id, identity, identity_type, first_failing_seq, resume_after, failure_category) select 'Order', v, 'All', '', 'a', 'uuid', 1, 1, 'Apply' from generate_series(1, 3) as v");

        var before = await tables();
        var plan = await theCleanup.PlanAsync("orders", 1);
        plan.Objections.ShouldBeEmpty();

        // This release does not know that member, an earlier one wrote it down
        plan.Contents.MemberNames.ShouldContain("OrderCount");
        var items = plan.Databases.ShouldHaveSingleItem().Remains.Items;
        items.Where(x => x.Kind == "table").Select(x => x.Name.Split('.')[1])
            .ShouldBe(["mt_doc_customertotal", "mt_doc_order", "mt_doc_ordercount", "mt_doc_orderdetail"], ignoreOrder: true);
        if (partitioned) items.First(x => x.Kind == "table").Size.ShouldEndWith("partitions");
        items.Where(x => x.Kind == "progression").Select(x => x.Name)
            .ShouldBe(["CustomerTotal", "Order", "OrderCount", "OrderDetail", "Orders"], ignoreOrder: true);
        items.Single(x => x.Kind == "dead letters").ShouldBe(new ProjectionVersionRemnant("dead letters", "OrderDetail", "1 row"));
        items.Single(x => x.Kind == "parked identities").Name.ShouldBe("Order");

        // Nothing happened yet
        (await tables()).ShouldBe(before);

        (await theCleanup.ExecuteAsync(plan)).ShouldHaveSingleItem().Problem.ShouldBeNull();

        (await tables()).ShouldAllBe(x => x.Contains("_2") || x.Contains("_3"));
        (await tables()).ShouldBe(before.Where(x => x.Contains("_2") || x.Contains("_3")));
        (await Progress()).ShouldAllBe(x => x.Contains(":V2:") || x.Contains(":V3:"));
        (await List($"select coalesce(data ->> 'ProjectionVersion', 'none') from {SchemaName}.mt_doc_deadletterevent order by 1"))
            .ShouldBe(["2", "3", "none"]);
        (await List($"select projection_version from {SchemaName}.mt_parked_identities order by 1")).ShouldBe(["2", "3"]);

        // Again is fine, and there is nothing to do
        plan = await theCleanup.PlanAsync("Orders", 1);
        plan.Databases.Single().Remains.Items.ShouldBeEmpty();
        plan.Contents.MemberNames.ShouldNotContain("OrderCount");

        // Both versions still work
        var tenant = partitioned ? "one" : null;
        await Place(Guid.NewGuid(), "blue", 2, tenant);
        await CatchUp();
        (await Read(_order, "blue", tenant)).Total.Orders.Count.ShouldBe(2);
        (await Read(_order, "blue", tenant, NewOrders)).Total.Orders.Count.ShouldBe(2);
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task never_a_version_that_is_registered_or_that_was_just_running()
    {
        await threeVersions();

        var objections = (await theCleanup.PlanAsync("Orders", 2)).Objections;
        objections.Count.ShouldBe(2);
        objections[0].ShouldContain("served");
        objections[1].ShouldContain("Version 3 takes over from version 2, and it is Promoted");
        (await theCleanup.PlanAsync("Orders", 3)).Objections.ShouldHaveSingleItem().ShouldContain("current");
        var forced = await theCleanup.PlanAsync("Orders", 2);
        await Should.ThrowAsync<InvalidOperationException>(() =>
            theCleanup.ExecuteAsync(forced with { Objections = [] }));

        // Something made progress for version 1 a moment ago
        var plan = await theStore.Advanced.ProjectionCleanup.PlanAsync("Orders", 1);
        plan.Databases.Single().Problem.ShouldContain("still running it");
        (await theStore.Advanced.ProjectionCleanup.ExecuteAsync(plan)).Single().Problem.ShouldNotBeNull();
        (await tables()).ShouldContain("mt_doc_order");
    }

    [Fact]
    public async Task a_table_that_another_part_of_the_application_uses_stays()
    {
        await threeVersions();
        await Replace(opts =>
        {
            Orders(opts, "release 3", 3, p => p.KeepPriorVersion(2));
            opts.Schema.For<OrderCount>(); // reads what version 1 left there
        });

        var plan = await theCleanup.PlanAsync("Orders", 1);
        plan.Databases.Single().Remains.Items.ShouldNotContain(x => x.Name.EndsWith("mt_doc_ordercount"));
        await theCleanup.ExecuteAsync(plan);
        (await tables()).ShouldContain("mt_doc_ordercount");
    }

    [Fact]
    public async Task something_that_somebody_built_on_a_table()
    {
        await threeVersions();
        await List($"create view {SchemaName}.report as select id from {SchemaName}.mt_doc_orderdetail");

        var plan = await theCleanup.PlanAsync("Orders", 1);
        (await theCleanup.ExecuteAsync(plan)).Single().Problem.ShouldContain("other objects depend on it");

        // It goes on where it stopped
        await List($"drop view {SchemaName}.report");
        (await theCleanup.ExecuteAsync(await theCleanup.PlanAsync("Orders", 1))).Single().Problem.ShouldBeNull();
        (await tables()).ShouldNotContain("mt_doc_orderdetail");
        (await Progress()).ShouldNotContain(x => x.StartsWith("Orders:All"));
    }

    [Fact]
    public async Task a_version_from_before_anything_was_recorded()
    {
        StoreOptions(opts => Orders(opts, "release 5", 5, p => p.Add(new OrderCountProjection("release 5"))));
        await Place(_order, "blue", 1);
        await CatchUp();

        // Another version in one step, without keeping the prior one
        NextRelease(opts => Orders(opts, "release 6", 6));
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await theCleanup.PlanAsync("Orders", 5)).Databases.Single().Problem.ShouldContain("has not caught up");

        await CatchUp();
        var remains = (await theCleanup.PlanAsync("Orders", 5)).Databases.Single();
        remains.Problem.ShouldBeNull();
        remains.Remains.NotRecognized.ShouldHaveSingleItem().ShouldEndWith("mt_doc_ordercount_5");

        await theCleanup.ExecuteAsync(await theCleanup.PlanAsync("Orders", 5));
        (await tables()).ShouldBe(["mt_doc_customertotal_6", "mt_doc_order_6", "mt_doc_ordercount_5", "mt_doc_orderdetail_6"]);
    }
}
