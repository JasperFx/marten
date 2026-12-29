#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections.Flattened;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Xunit;

namespace TenantPartitionedEventsTests.Projections;

/// <summary>
///     #6521: an async <see cref="FlatTableProjection" /> under <c>UseTenantPartitionedEvents</c>. The table has no
///     tenant column, so the rows of every tenant are in the one table, keyed here by the stream.
/// </summary>
public class flat_table_projection_async_per_tenant: PartitionedStoreContext
{
    protected override string SchemaPrefix => "tp_flat";

    private readonly FtTallyProjection _projection = new();

    protected override void ConfigureStore(StoreOptions opts)
    {
        opts.Projections.Add(_projection, ProjectionLifecycle.Async);
    }

    private async Task<(Guid Alpha, Guid Beta, string AlphaTenant, string BetaTenant)> appendForTwoTenants()
    {
        var alpha = "alpha_" + Guid.NewGuid().ToString("N")[..8];
        var beta = "beta_" + Guid.NewGuid().ToString("N")[..8];
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, alpha, beta);

        var alphaStream = Guid.NewGuid();
        var betaStream = Guid.NewGuid();

        await using (var session = Store.LightweightSession(alpha))
        {
            session.Events.StartStream(alphaStream, new FtTallied(10), new FtTallied(5));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var session = Store.LightweightSession(beta))
        {
            session.Events.StartStream(betaStream, new FtTallied(100), new FtTallied(1), new FtTallied(1));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return (alphaStream, betaStream, alpha, beta);
    }

    private async Task<Dictionary<Guid, int>> readTotals()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select id, total from {Schema}.ft_tallies";

        var totals = new Dictionary<Guid, int>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            totals[reader.GetGuid(0)] = reader.GetInt32(1);
        }

        return totals;
    }

    [Fact]
    public async Task the_continuous_daemon_writes_the_rows_of_every_tenant()
    {
        var (alphaStream, betaStream, _, _) = await appendForTwoTenants();

        using var daemon = await Store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(60));

        var totals = await readTotals();
        totals[alphaStream].ShouldBe(15);
        totals[betaStream].ShouldBe(102);
    }

    // Limitation pins, as it was before #6521 and still is: under UseTenantPartitionedEvents a rebuild goes tenant
    // by tenant, and the teardown of a tenant deletes "where tenant_id = ..." from the projection's table. A flat
    // table has no such column, so neither rebuild gets past its teardown. A fix has to decide what a rebuild of
    // one tenant does to a table that is not tenanted, and flips these two.

    [Fact]
    public async Task a_rebuild_of_the_whole_store_fails_in_its_teardown()
    {
        await appendForTwoTenants();

        using var daemon = await Store.BuildProjectionDaemonAsync();

        var ex = await Should.ThrowAsync<MartenCommandException>(() =>
            daemon.RebuildProjectionAsync(FtTallyProjection.ProjectionName, CancellationToken.None));

        ex.Message.ShouldContain("column \"tenant_id\" does not exist");
    }

    [Fact]
    public async Task a_rebuild_of_one_tenant_fails_in_its_teardown()
    {
        var (_, _, alpha, _) = await appendForTwoTenants();

        using var daemon = await Store.BuildProjectionDaemonAsync();

        var ex = await Should.ThrowAsync<MartenCommandException>(() =>
            daemon.RebuildProjectionAsync(FtTallyProjection.ProjectionName, alpha, CancellationToken.None));

        ex.Message.ShouldContain("column \"tenant_id\" does not exist");
    }
}

public record FtTallied(int Amount);

public class FtTallyProjection: FlatTableProjection
{
    public const string ProjectionName = "FtTallies";

    public FtTallyProjection(): base("ft_tallies", SchemaNameSource.EventSchema)
    {
        Name = ProjectionName;

        Table.AddColumn<Guid>("id").AsPrimaryKey();

        Project<FtTallied>(map => map.Increment(x => x.Amount, "total"));
    }
}
