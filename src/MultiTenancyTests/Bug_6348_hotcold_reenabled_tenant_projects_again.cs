using System;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Daemon.Coordination;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace MultiTenancyTests;

public record Bug6348Ping;

public class Bug6348PingCount
{
    public string Id { get; set; } = null!;
    public int Count { get; set; }

    public void Apply(Bug6348Ping _) => Count++;
}

/// <summary>
///     marten#6348: under HotCold and master-table tenancy, a tenant that is disabled (its database evicted) and
///     enabled again (a new database under the same identifier) has to project again, and the other tenants' daemons
///     are left alone while that happens.
/// </summary>
[Collection("multi-tenancy")]
public class Bug_6348_hotcold_reenabled_tenant_projects_again: IAsyncLifetime
{
    private const string MasterSchema = "tenants_6348";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private IHost _host = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(MasterSchema);

        var tenantA = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant5");
        var tenantB = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant6");
        await conn.CloseAsync();

        _host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddMarten(opts =>
                    {
                        opts.MultiTenantedDatabasesWithMasterDatabaseTable(x =>
                        {
                            x.ConnectionString = ConnectionSource.ConnectionString;
                            x.SchemaName = MasterSchema;
                            x.SeedDatabases.Register("tenant_a", tenantA);
                            x.SeedDatabases.Register("tenant_b", tenantB);
                        });

                        opts.DatabaseSchemaName = "bug_6348";
                        opts.Events.StreamIdentity = StreamIdentity.AsString;
                        opts.Projections.LeadershipPollingTime = 100;
                        opts.Projections.Snapshot<Bug6348PingCount>(SnapshotLifecycle.Async);
                    })
                    .AddAsyncDaemon(DaemonMode.HotCold)
                    .ApplyAllDatabaseChangesOnStartup();
            }).StartAsync();

        theStore = _host.Services.GetRequiredService<IDocumentStore>();
        await theStore.Advanced.Clean.DeleteAllEventDataAsync();
        await theStore.Advanced.Clean.DeleteAllDocumentsAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task pingAndWaitAsync(string tenantId, string streamId)
    {
        await using (var session = theStore.LightweightSession(tenantId))
        {
            session.Events.Append(streamId, new Bug6348Ping());
            await session.SaveChangesAsync();
        }

        var database = await theStore.Storage.FindOrCreateDatabase(tenantId);
        await database.WaitForNonStaleProjectionDataAsync(Timeout);
    }

    private async Task<int> countFor(string tenantId, string streamId)
    {
        await using var query = theStore.QuerySession(tenantId);
        return (await query.LoadAsync<Bug6348PingCount>(streamId))?.Count ?? 0;
    }

    [Fact]
    public async Task a_tenant_disabled_and_enabled_again_projects_again()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;
        var coordinator = _host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>();

        await pingAndWaitAsync("tenant_a", "a1");
        await pingAndWaitAsync("tenant_b", "b1");

        var tenantBDaemon = await coordinator.DaemonForDatabase("tenant_b");

        // Disabling evicts tenant_a's database; give the coordinator a few passes to retire its daemon
        await tenancy.DisableTenantAsync("tenant_a");
        await Task.Delay(TimeSpan.FromSeconds(1));

        // Enabled again: a new MartenDatabase under the same identifier
        await tenancy.EnableTenantAsync("tenant_a");
        await Task.Delay(TimeSpan.FromSeconds(1));

        await pingAndWaitAsync("tenant_a", "a1");
        (await countFor("tenant_a", "a1")).ShouldBe(2);

        // A tenant still enabled keeps projecting, on the same daemon: only tenant_a's daemon was retired
        await pingAndWaitAsync("tenant_b", "b1");
        (await countFor("tenant_b", "b1")).ShouldBe(2);
        (await coordinator.DaemonForDatabase("tenant_b")).ShouldBeSameAs(tenantBDaemon);
    }
}
