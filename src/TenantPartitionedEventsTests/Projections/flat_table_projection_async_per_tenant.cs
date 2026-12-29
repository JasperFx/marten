#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Daemon;
using Marten.Events.Projections.Flattened;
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

    // The table has no tenant column, so a rebuild empties all of it, once, and then replays every tenant

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, 4)]
    [InlineData(false, 4)]
    public async Task a_store_wide_rebuild_empties_the_table_and_replays_every_tenant(bool useSqlRebuild,
        int? maxConcurrentRebuilds)
    {
        _projection.UseSqlRebuild = useSqlRebuild;

        var (alphaStream, betaStream, alpha, beta) = await appendForTwoTenants();
        await Store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        // A row that no event writes, to see that the table is emptied
        await execute($"insert into {Schema}.ft_tallies (id, total) values ('{Guid.NewGuid()}', 7)");

        using var daemon = await Store.BuildProjectionDaemonAsync();
        ((ProjectionDaemon)daemon).MaxConcurrentRebuildsPerDatabase = maxConcurrentRebuilds;

        var ranges = _projection.SqlRebuildRangesWritten;

        await daemon.RebuildProjectionAsync(FtTallyProjection.ProjectionName, CancellationToken.None);
        await shouldHaveTheTotals(alphaStream, betaStream);
        (_projection.SqlRebuildRangesWritten > ranges).ShouldBe(useSqlRebuild,
            _projection.LastSqlRebuildFallbackReason);

        // Again, by the other ways to ask for it, now that there is progress and there are rows
        await daemon.RebuildProjectionAsync(typeof(FtTallyProjection), CancellationToken.None);
        await shouldHaveTheTotals(alphaStream, betaStream);
        await daemon.RebuildProjectionAsync(FtTallyProjection.ProjectionName, null, CancellationToken.None);
        await shouldHaveTheTotals(alphaStream, betaStream);

        // Every tenant has its progress, so the continuous daemon goes on where the rebuild ended
        await append(alpha, alphaStream, new FtTallied(1));
        await append(beta, betaStream, new FtTallied(2));
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(60));

        var totals = await readTotals();
        totals.Count.ShouldBe(2);
        totals[alphaStream].ShouldBe(16);
        totals[betaStream].ShouldBe(104);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_store_wide_rebuild_while_the_shards_of_the_tenants_run(bool useSqlRebuild)
    {
        _projection.UseSqlRebuild = useSqlRebuild;

        var (alphaStream, betaStream, _, _) = await appendForTwoTenants();

        using var daemon = await Store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(60));
        await shouldHaveTheTotals(alphaStream, betaStream);

        await daemon.RebuildProjectionAsync(FtTallyProjection.ProjectionName, CancellationToken.None);
        await shouldHaveTheTotals(alphaStream, betaStream);
    }

    [Fact]
    public async Task a_rebuild_of_one_tenant_is_refused_and_changes_nothing()
    {
        var (alphaStream, betaStream, alpha, beta) = await appendForTwoTenants();

        using var daemon = await Store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(60));

        var ex = await Should.ThrowAsync<NotSupportedException>(() =>
            daemon.RebuildProjectionAsync(FtTallyProjection.ProjectionName, alpha, CancellationToken.None));

        ex.Message.ShouldContain($"cannot be rebuilt for the tenant '{alpha}' alone");
        ex.Message.ShouldContain("Rebuild the projection store-wide");

        (await Should.ThrowAsync<NotSupportedException>(() => daemon.RebuildProjectionAsync(
            FtTallyProjection.ProjectionName, alpha, TimeSpan.FromMinutes(1), CancellationToken.None)))
            .Message.ShouldBe(ex.Message);

        await shouldHaveTheTotals(alphaStream, betaStream);

        // The tenant's shard still runs
        await append(alpha, alphaStream, new FtTallied(1));
        await append(beta, betaStream, new FtTallied(1));
        await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(60));
        (await readTotals())[alphaStream].ShouldBe(16);
    }

    [Fact]
    public async Task the_store_refuses_the_teardown_of_one_tenant_as_well()
    {
        var (_, _, alpha, _) = await appendForTwoTenants();

        await Should.ThrowAsync<NotSupportedException>(() =>
            ((IEventStore<IDocumentOperations, IQuerySession>)Store).DeleteProjectionProgressAsync(
                (IEventDatabase)Store.Storage.Database, FtTallyProjection.ProjectionName, alpha,
                CancellationToken.None));
    }

    private async Task shouldHaveTheTotals(Guid alphaStream, Guid betaStream)
    {
        var totals = await readTotals();
        totals.Count.ShouldBe(2);
        totals[alphaStream].ShouldBe(15);
        totals[betaStream].ShouldBe(102);
    }

    private async Task append(string tenantId, Guid stream, params object[] events)
    {
        await using var session = Store.LightweightSession(tenantId);
        session.Events.Append(stream, events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static async Task execute(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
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

public class FtTallySummary
{
    public Guid Id { get; set; }
    public int Total { get; set; }

    public void Apply(FtTallied e) => Total += e.Amount;
}

/// <summary>
///     #6521: a composite with a flat table in it, next to documents that are tenanted
/// </summary>
public class composite_with_a_flat_table_async_per_tenant: PartitionedStoreContext
{
    protected override string SchemaPrefix => "tp_flatc";

    protected override void ConfigureStore(StoreOptions opts)
    {
        opts.Projections.CompositeProjectionFor("FtComposite", x =>
        {
            x.Add<FtTallyProjection>();
            x.Snapshot<FtTallySummary>();
        });
    }

    [Fact]
    public async Task a_store_wide_rebuild_empties_the_table_once_and_the_documents_per_tenant()
    {
        var tenants = new[]
        {
            "alpha_" + Guid.NewGuid().ToString("N")[..8], "beta_" + Guid.NewGuid().ToString("N")[..8]
        };
        // Marten creates the table of a flat table projection that is registered by itself, and not of a member of a
        // composite
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await using var create = conn.CreateCommand();
            create.CommandText =
                $"create table {Schema}.ft_tallies (id uuid constraint pkey_ft_tallies_id primary key, total integer)";
            await create.ExecuteNonQueryAsync();
        }

        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenants);

        var streams = new Dictionary<string, Guid>();
        foreach (var tenant in tenants)
        {
            streams[tenant] = Guid.NewGuid();
            await using var session = Store.LightweightSession(tenant);
            session.Events.StartStream(streams[tenant], new FtTallied(10), new FtTallied(tenant.Length));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await Store.BuildProjectionDaemonAsync();
        for (var i = 0; i < 2; i++)
        {
            await daemon.RebuildProjectionAsync("FtComposite", CancellationToken.None);

            foreach (var tenant in tenants)
            {
                await using var query = Store.QuerySession(tenant);
                (await query.LoadAsync<FtTallySummary>(streams[tenant], TestContext.Current.CancellationToken))!.Total
                    .ShouldBe(10 + tenant.Length);
            }

            await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"select string_agg(total::text, ',' order by total) from {Schema}.ft_tallies";
            (await cmd.ExecuteScalarAsync()).ShouldBe($"{10 + tenants[1].Length},{10 + tenants[0].Length}");
        }

        (await Should.ThrowAsync<NotSupportedException>(() =>
                daemon.RebuildProjectionAsync("FtComposite", tenants[0], CancellationToken.None)))
            .Message.ShouldContain("ft_tallies");
    }
}
