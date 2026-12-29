using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.Internals;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Xunit;

namespace DaemonTests.ProjectionDefinitions;

/// <summary>
/// marten#6006: with a database per tenant, the stored definition of a projection lives in each tenant database.
/// One database can hold a changed definition while another has not seen the new build yet, and a change is
/// accepted per database or in all of them.
/// </summary>
public class projection_definitions_with_a_database_per_tenant: IAsyncLifetime
{
    private const string Schema = "projection_definitions_by_database";
    private const string Projection = DefinitionTestContext.Projection;

    private string _tenant3 = null!;
    private string _tenant4 = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.AdminConnectionString);
        await conn.OpenAsync(Token);

        _tenant3 = await createDatabaseIfNotExists(conn, "tenant3");
        _tenant4 = await createDatabaseIfNotExists(conn, "tenant4");

        foreach (var connectionString in new[] { _tenant3, _tenant4 })
        {
            await using var tenant = new NpgsqlConnection(connectionString);
            await tenant.OpenAsync(Token);
            await tenant.DropSchemaAsync(Schema);
        }
    }

    public ValueTask DisposeAsync() => default;

    // The databases the other database-per-tenant daemon tests use, created once and kept
    private static async Task<string> createDatabaseIfNotExists(NpgsqlConnection conn, string databaseName)
    {
        if (!await conn.DatabaseExists(databaseName))
        {
            await new DatabaseSpecification().BuildDatabase(conn, databaseName);
        }

        return new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Database = databaseName }
            .ConnectionString;
    }

    private DocumentStore aNode<TProjection>() where TProjection : Marten.Events.Aggregation.SingleStreamProjection<DefTrip, Guid>, new()
    {
        return DocumentStore.For(opts =>
        {
            opts.DatabaseSchemaName = Schema;
            opts.DisableNpgsqlLogging = true;
            opts.MultiTenantedDatabases(x =>
            {
                x.AddSingleTenantDatabase(_tenant3, "tenant3");
                x.AddSingleTenantDatabase(_tenant4, "tenant4");
            });

            DefinitionTestContext.Node<TProjection>(ProjectionDefinitionTracking.Warn, new RecordingLogger())(opts);
        });
    }

    private static async Task appendAsync(IDocumentStore store, string tenant, params object[] events)
    {
        await using var session = store.LightweightSession(tenant);
        session.Events.StartStream<DefTrip>(Guid.NewGuid(), events);
        await session.SaveChangesAsync(Token);
    }

    private static async Task runAsync(DocumentStore store, string tenant)
    {
        using var daemon = await store.BuildProjectionDaemonAsync(tenant);
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();
    }

    [Fact]
    public async Task each_tenant_database_keeps_its_own_definition()
    {
        using var old = aNode<DefTripProjectionA>();
        await appendAsync(old, "tenant3", new DefTripStarted("three"), new DefTripEnded());
        await appendAsync(old, "tenant4", new DefTripStarted("four"), new DefTripEnded());

        // Only tenant3's shard has started
        await runAsync(old, "tenant3");

        (await old.Advanced.FetchProjectionDefinitionsAsync("tenant3", Token)).Single().Name.ShouldBe(Projection);
        (await old.Advanced.FetchProjectionDefinitionsAsync("tenant4", Token)).ShouldBeEmpty();

        await runAsync(old, "tenant4");

        var all = await old.Advanced.FetchProjectionDefinitionsAsync(Token);
        all.Count.ShouldBe(2);
        all.Select(x => x.DatabaseIdentifier).Distinct().Count().ShouldBe(2);
        all.ShouldAllBe(x => !x.IsMixed);

        // The new build reaches tenant3 first
        using var changed = aNode<DefTripProjectionB>();
        await runAsync(changed, "tenant3");

        (await changed.Advanced.FetchProjectionDefinitionsAsync("tenant3", Token)).Single().IsMixed.ShouldBeTrue();
        (await changed.Advanced.FetchProjectionDefinitionsAsync("tenant4", Token)).Single().IsMixed.ShouldBeFalse();

        await runAsync(changed, "tenant4");
        (await changed.Advanced.FetchProjectionDefinitionsAsync(Token)).ShouldAllBe(x => x.IsMixed);

        // Accepted in one database, then in the rest
        (await changed.Advanced.AcceptProjectionDefinitionAsync(Projection, "tenant3", Token)).ShouldBe(1);
        (await changed.Advanced.FetchProjectionDefinitionsAsync("tenant3", Token)).Single().IsMixed.ShouldBeFalse();
        (await changed.Advanced.FetchProjectionDefinitionsAsync("tenant4", Token)).Single().IsMixed.ShouldBeTrue();

        (await changed.Advanced.AcceptProjectionDefinitionAsync(Projection, Token)).ShouldBe(1);
        (await changed.Advanced.FetchProjectionDefinitionsAsync(Token)).ShouldAllBe(x => !x.IsMixed);
    }
}
