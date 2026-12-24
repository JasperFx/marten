using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Events.Projections.Flattened;
using Marten.Exceptions;
using Marten.Services;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: one release of a composite after another, forward and back
/// </summary>
public class releases_of_a_composite: CompositeContext
{
    private readonly Guid _order = Guid.NewGuid();
    private readonly Guid _later = Guid.NewGuid();

    private Task release(uint version, uint? prior = null, string name = null) => Replace(opts =>
        Orders(opts, name ?? "release " + version, version, p =>
        {
            if (prior != null) p.KeepPriorVersion(prior.Value);
        }));

    private Task start() => theStore.ProjectionVersions.StartAsync(CancellationToken.None);

    private async Task firstRelease()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1));
        await Place(_order, "blue", 1);
        await CatchUp();
    }

    [Fact]
    public async Task the_prior_version_can_go_once_the_new_one_caught_up()
    {
        await firstRelease();
        await release(2, 1);
        await start();

        // Nothing was built yet, for any of the members
        await release(2);
        await Should.ThrowAsync<ProjectionVersionNotServedException>(start);

        await release(2, 1);
        await start();
        await CatchUp();

        await release(2);
        await start();
        await Place(_later, "blue", 2);
        await CatchUp();

        var (order, detail, total) = await Read(_later, "blue");
        order.By.ShouldBe("release 2");
        detail.LoadedOrderBy.ShouldBeNull();
        total.Orders.Count.ShouldBe(2);

        // What the prior version had stays as it was
        (await List($"select count(*) from {SchemaName}.mt_doc_order")).ShouldBe(["1"]);
    }

    [Fact]
    public async Task going_back_and_forward_again()
    {
        await firstRelease();
        await release(2, 1);
        await CatchUp();

        // The release before knows nothing of version 2, and goes on with its own
        await release(1, name: "release 1 again");
        await Place(_later, "blue", 2);
        await CatchUp();
        (await Read(_later, "blue")).Total.Orders.Count.ShouldBe(2);
        (await List($"select count(*) from {SchemaName}.mt_doc_order_2")).ShouldBe(["1"]);

        await release(2, 1);
        await CatchUp();
        foreach (var versions in new ProjectionVersionSelector[][] { [], [NewOrders] })
        {
            var (order, detail, total) = await Read(_later, "blue", null, versions);
            order.Amount.ShouldBe(2);
            detail.Amount.ShouldBe(2);
            total.Orders.Count.ShouldBe(2);
        }

        (await Read(_later, "blue", null, NewOrders)).Total.By.ShouldBe("release 2");
    }

    [Fact]
    public async Task a_flat_table_for_each_version()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1, p => p.Add(new OrderAmounts("order_amounts"))));
        await Place(_order, "blue", 1);
        await CatchUp();

        // Two versions can't write the same rows
        Should.Throw<InvalidProjectionException>(() => NextRelease(opts => Orders(opts, "release 2", 2, p =>
        {
            p.Add(new OrderAmounts("order_amounts"));
            p.KeepPriorVersion(1);
        }))).Message.ShouldContain("order_amounts");

        NextRelease(opts => Orders(opts, "release 2", 2, p =>
        {
            p.Add(new OrderAmounts("order_amounts_2"));
            p.KeepPriorVersion(1, prior => prior.Replace<OrderAmounts>(new OrderAmounts("order_amounts")));
        }));
        await Place(_later, "blue", 2);
        await CatchUp();

        foreach (var table in new[] { "order_amounts", "order_amounts_2" })
        {
            (await List($"select amount from {SchemaName}.{table} order by 1")).ShouldBe(["1", "2"], table);
        }

        // Recorded when that release started, so that a later one can remove it
        await start();
        await Replace(opts => Orders(opts, "release 3", 3, p =>
        {
            p.Add(new OrderAmounts("order_amounts_3"));
            p.KeepPriorVersion(2, prior => prior.Replace<OrderAmounts>(new OrderAmounts("order_amounts_2")));
        }));
        await CatchUp();
        await NothingRunsTheOneBefore(2);
        var cleanup = ProjectionVersionCleanup.For(theStore, TimeSpan.Zero)!;
        (await cleanup.ExecuteAsync(await cleanup.PlanAsync("Orders", 1))).ShouldHaveSingleItem().Problem.ShouldBeNull();
        (await List($"select tablename from pg_tables where schemaname = '{SchemaName}' and tablename like 'order_amounts%'"))
            .ShouldBe(["order_amounts_2", "order_amounts_3"], ignoreOrder: true);
    }
}

public class OrderAmounts: FlatTableProjection
{
    public OrderAmounts(string table): base(table, SchemaNameSource.EventSchema)
    {
        Table.AddColumn<Guid>("id").AsPrimaryKey();
        Project<OrderPlaced>(map => map.Map(x => x.Amount));
    }
}

/// <summary>
///     marten#6420: removing a version from many databases goes one database at a time, and can be done again
/// </summary>
public class removing_a_version_from_several_databases: IAsyncLifetime
{
    private const string Schema = "removing_from_several";
    private static readonly string[] Databases = ["removed_one", "removed_two"];

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(Schema);
        foreach (var name in Databases)
        {
            await conn.CreateCommand($"drop database if exists {name} with (force)").ExecuteNonQueryAsync();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static DocumentStore release(uint version, uint? prior) => DocumentStore.For(opts =>
    {
        opts.DatabaseSchemaName = Schema;
        opts.DisableNpgsqlLogging = true;
        opts.MultiTenantedWithSingleServer(ConnectionSource.ConnectionString, x => x.WithTenants(Databases));
        opts.Projections.CompositeProjectionFor("Orders", p =>
        {
            p.Version = version;
            p.Add(new OrderProjection("release " + version));
            p.Add(new OrderDetailProjection("release " + version), 2);
            if (prior != null) p.KeepPriorVersion(prior.Value);
        });
    });

    private static async Task<long> scalar(string database, string sql)
    {
        var connection = new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Database = database };
        await using var conn = new NpgsqlConnection(connection.ConnectionString);
        await conn.OpenAsync();
        return (long)(await conn.CreateCommand(sql).ExecuteScalarAsync())!;
    }

    // The releases that had the version before this one are gone
    private static async Task retire(DocumentStore store, uint version)
    {
        using var daemon = await store.BuildProjectionDaemonAsync(Databases[0]);
        await daemon.CatchUpAsync(CancellationToken.None);
        (await store.Advanced.ProjectionRollouts.FetchStateAsync("Orders", version)).ShouldBe(ProjectionRolloutState.Retired);
    }

    private static Task<long> tables(string database) => scalar(database,
        $"select count(*) from pg_tables where schemaname = '{Schema}' and tablename in ('mt_doc_order', 'mt_doc_orderdetail')");

    [Fact]
    public async Task one_that_fails_does_not_stop_the_others()
    {
        var filled = new HashSet<string>();
        for (uint version = 1; version < 4; version++)
        {
            await using var store = release(version, version == 1 ? null : version - 1);

            // The new version takes over when it is ready in all of them, and the first one does not know that yet
            foreach (var database in Databases.Concat(Databases))
            {
                if (version == 1 && filled.Add(database))
                {
                    await using var session = store.LightweightSession(database);
                    session.Events.StartStream(Guid.NewGuid(), new OrderPlaced("blue", 1));
                    await session.SaveChangesAsync();
                }

                using var daemon = await store.BuildProjectionDaemonAsync(database);
                await daemon.CatchUpAsync(CancellationToken.None);
            }
        }

        await using var last = release(3, 2);
        await retire(last, 2);
        var cleanup = ProjectionVersionCleanup.For(last, TimeSpan.Zero)!;

        // Somebody's own view on a table of version 1, in the first database
        await scalar("removed_one", $"create view {Schema}.mine as select id from {Schema}.mt_doc_order; select 1::bigint");

        var plan = await cleanup.PlanAsync("Orders", 1);
        plan.Databases.Count.ShouldBe(2);
        var results = await cleanup.ExecuteAsync(plan);
        results.Count(x => x.Problem != null).ShouldBe(1);
        (await tables("removed_two")).ShouldBe(0);
        (await tables("removed_one")).ShouldBeGreaterThan(0);

        // Again does what is left. One database can be named.
        await scalar("removed_one", $"drop view {Schema}.mine; select 1::bigint");
        plan = await cleanup.PlanAsync("Orders", 1, "removed_one");
        plan.Databases.ShouldHaveSingleItem().Remains.Items.ShouldNotBeEmpty();
        (await cleanup.ExecuteAsync(plan)).ShouldHaveSingleItem().Problem.ShouldBeNull();
        (await tables("removed_one")).ShouldBe(0);
        (await scalar("removed_one", $"select count(*) from {Schema}.mt_doc_order_2")).ShouldBe(1);
        (await scalar("removed_one", $"select count(*) from {Schema}.mt_event_progression where name like 'Order%' and name !~ ':V[23]:'")).ShouldBe(0);
    }
}
