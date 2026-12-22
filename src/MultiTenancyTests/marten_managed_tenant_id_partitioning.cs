using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Metadata;
using Marten.Schema;
using Marten.Storage;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using Weasel.Postgresql.Tables.Partitioning;
using Xunit;

namespace MultiTenancyTests;

public class MartenManagedPartitioningFixture: StoreFixture, IAsyncLifetime
{
    public const string Schema = "marten_managed_partitioning";

    public MartenManagedPartitioningFixture(): base(Schema)
    {
        Options.Policies.AllDocumentsAreMultiTenanted();
        Options.Policies.PartitionMultiTenantedDocumentsUsingMartenManagement("tenants");
        Options.Events.TenancyStyle = TenancyStyle.Conjoined;

        Options.Schema.For<Target>();
        Options.Schema.For<User>();

        #region sample_exempt_from_partitioning_through_fluent_interface

        Options.Schema.For<DocThatShouldBeExempted2>().DoNotPartition();

        #endregion

        Options.Projections.LiveStreamAggregation<SimpleAggregate>();
    }

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        try { await conn.DropSchemaAsync("tenants"); } catch (Exception) { }
        try { await conn.DropSchemaAsync(Schema); } catch (Exception) { }
    }

    public ValueTask DisposeAsync() => default;
}

[CollectionDefinition("marten_managed_partitioning")]
public class MartenManagedPartitioningCollection: ICollectionFixture<MartenManagedPartitioningFixture>
{
}

[Collection("marten_managed_partitioning")]
public class marten_managed_tenant_id_partitioning: StoreContext<MartenManagedPartitioningFixture>, IAsyncLifetime
{
    public marten_managed_tenant_id_partitioning(MartenManagedPartitioningFixture fixture): base(fixture)
    {
    }

    public override async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        try { await conn.DropSchemaAsync("tenants"); } catch (Exception) { }
        try { await conn.DropSchemaAsync(MartenManagedPartitioningFixture.Schema); } catch (Exception) { }

        // Reset the store's cached schema state so it will recreate tables after the schema drop
        ((MartenDatabase)theStore.Storage.Database).ResetSchemaExistenceChecks();
    }

    public override ValueTask DisposeAsync() => base.DisposeAsync();

    [Fact]
    public async Task can_build_storage_with_dynamic_tenants()
    {
        #region sample_add_managed_tenants_at_runtime

        await theStore
            .Advanced
            // This is ensuring that there are tenant id partitions for all multi-tenanted documents
            // with the named tenant ids
            .AddMartenManagedTenantsAsync(CancellationToken.None, "a1", "a2", "a3");

        #endregion

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var targetTable = await theStore.Storage.Database.ExistingTableFor(typeof(Target));
        assertTableHasTenantPartitions(targetTable, "a1", "a2", "a3");

        var userTable = await theStore.Storage.Database.ExistingTableFor(typeof(User));
        assertTableHasTenantPartitions(userTable, "a1", "a2", "a3");

    }

    [Fact]
    public async Task add_then_remove_tenants_at_runtime()
    {
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var statuses = await theStore
            .Advanced
            // This is ensuring that there are tenant id partitions for all multi-tenanted documents
            // with the named tenant ids
            .AddMartenManagedTenantsAsync(CancellationToken.None, "a1", "a2", "a3");

        foreach (var status in statuses)
        {
            status.Status.ShouldBe(PartitionMigrationStatus.Complete);
        }

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync(TestContext.Current.CancellationToken);

        await theStore.Advanced.RemoveMartenManagedTenantsAsync(["a2"], CancellationToken.None);

        var targetTable = await theStore.Storage.Database.ExistingTableFor(typeof(Target));
        assertTableHasTenantPartitions(targetTable, "a1", "a3");

        var userTable = await theStore.Storage.Database.ExistingTableFor(typeof(User));
        assertTableHasTenantPartitions(userTable, "a1", "a3");
    }

    [Fact]
    public async Task delete_all_tenant_data_will_drop_partitions()
    {
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent), TestContext.Current.CancellationToken);

        var statuses = await theStore
            .Advanced
            // This is ensuring that there are tenant id partitions for all multi-tenanted documents
            // with the named tenant ids
            .AddMartenManagedTenantsAsync(CancellationToken.None, "a1", "a2", "a3");

        foreach (var status in statuses)
        {
            status.Status.ShouldBe(PartitionMigrationStatus.Complete);
        }

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync(TestContext.Current.CancellationToken);

        await theStore.Advanced.DeleteAllTenantDataAsync("a2", CancellationToken.None);

        var targetTable = await theStore.Storage.Database.ExistingTableFor(typeof(Target));
        assertTableHasTenantPartitions(targetTable, "a1", "a3");

        var userTable = await theStore.Storage.Database.ExistingTableFor(typeof(User));
        assertTableHasTenantPartitions(userTable, "a1", "a3");
    }

    // GH-6396: cleaning documents leaves the tenant registry alone; the registrations are configuration
    [Fact]
    public async Task delete_all_documents_keeps_the_managed_tenants_registered()
    {
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "a1", "a2");

        await using (var session = theStore.LightweightSession("a1"))
        {
            session.Store(Target.Random());
            await session.SaveChangesAsync();
        }

        await theStore.Advanced.Clean.DeleteAllDocumentsAsync(TestContext.Current.CancellationToken);

        (await registeredTenantsAsync()).ShouldBe(["a1", "a2"]);

        await using (var query = theStore.QuerySession("a1"))
        {
            (await query.Query<Target>().CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        }

        // The tenant can still take writes without being registered again
        await using (var session = theStore.LightweightSession("a2"))
        {
            session.Store(Target.Random());
            await session.SaveChangesAsync();
        }

        // Removing everything still removes the registry with the rest
        await theStore.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        var exists = await conn.CreateCommand("select to_regclass('tenants.mt_tenant_partitions') is not null")
            .ExecuteScalarAsync();
        exists.ShouldBe(false);
    }

    private async Task<string[]> registeredTenantsAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        var tenants = new List<string>();
        await using var reader = await conn
            .CreateCommand("select partition_value from tenants.mt_tenant_partitions order by partition_value")
            .ExecuteReaderAsync();
        while (await reader.ReadAsync()) tenants.Add(reader.GetString(0));

        return tenants.ToArray();
    }

    [Fact]
    public async Task should_not_build_storage_for_live_aggregations()
    {
        var streamId = theSession.Events.StartStream<SimpleAggregate>(new RandomEvent(), new BEvent()).Id;
        await theSession.SaveChangesAsync(TestContext.Current.CancellationToken);

        var aggregate = theSession.Events.AggregateStreamAsync<SimpleAggregate>(streamId, token: TestContext.Current.CancellationToken);
        aggregate.ShouldNotBeNull();

        await theStore
            .Advanced
            // This is ensuring that there are tenant id partitions for all multi-tenanted documents
            // with the named tenant ids
            .AddMartenManagedTenantsAsync(CancellationToken.None, "a1", "a2", "a3");

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        // Seeing if the table for SimpleAggregate exists, and it should *not*
        var table = await theStore.Storage.Database.ExistingTableFor(typeof(SimpleAggregate));
        table.ShouldBeNull();
    }

    [Fact]
    public async Task can_build_storage_with_dynamic_tenants_by_variable_tenant_and_suffix_mappings()
    {
        var tenantId1 = Guid.NewGuid().ToString();
        var tenantId2 = Guid.NewGuid().ToString();
        var tenantId3 = Guid.NewGuid().ToString();

        var names = new Dictionary<string, string>
        {
            { tenantId1, "a1" }, { tenantId2, "a2" }, { tenantId3, "a3" }
        };

        await theStore
            .Advanced
            // This is ensuring that there are tenant id partitions for all multi-tenanted documents
            // with the named tenant ids
            .AddMartenManagedTenantsAsync(CancellationToken.None, names);

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var targetTable = await theStore.Storage.Database.ExistingTableFor(typeof(Target));
        assertTableHasTenantPartitions(targetTable, "a1", "a2", "a3");

        var userTable = await theStore.Storage.Database.ExistingTableFor(typeof(User));
        assertTableHasTenantPartitions(userTable, "a1", "a2", "a3");

    }

    [Fact]
    public async Task can_build_then_add_additive_partitions_later()
    {
        await theStore.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "a1", "a2", "a3");

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        // Little overlap to prove it's idempotent
        var statuses = await theStore.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "a1", "b1", "b2");
        foreach (var status in statuses)
        {
            status.Status.ShouldBe(PartitionMigrationStatus.Complete);
        }

        var targetTable = await theStore.Storage.Database.ExistingTableFor(typeof(Target));
        assertTableHasTenantPartitions(targetTable, "a1", "a2", "a3", "b1", "b2");

        var userTable = await theStore.Storage.Database.ExistingTableFor(typeof(User));
        assertTableHasTenantPartitions(userTable, "a1", "a2", "a3", "b1", "b2");

        // b1/b2 are unique to this test. The store is shared across the class and caches its
        // managed-tenant set in memory, so dropping the schemas in InitializeAsync does not
        // evict them -- they get re-created for the next test, which then sees partitions it
        // never asked for. Every other test here works with a1/a2/a3, so only these two need
        // clearing.
        await theStore.Advanced.RemoveMartenManagedTenantsAsync(["b1", "b2"], CancellationToken.None);
    }



    private void assertTableHasTenantPartitions(Table table, params string[] tenantIds)
    {
        var partitioning = table.Partitioning.ShouldBeOfType<ListPartitioning>();
        partitioning.Partitions.Select(x => x.Suffix).OrderBy(x => x)
            .ShouldBe(tenantIds);
    }

    public static async Task sample_configuration()
    {
#if NET8_0_OR_GREATER

        #region sample_configure_marten_managed_tenant_partitioning

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddMarten(opts =>
        {
            opts.Connection(builder.Configuration.GetConnectionString("marten"));

            // Make all document types use "conjoined" multi-tenancy -- unless explicitly marked with
            // [SingleTenanted] or explicitly configured via the fluent interfce
            // to be single-tenanted
            opts.Policies.AllDocumentsAreMultiTenanted();

            // It's required to explicitly tell Marten which database schema to put
            // the mt_tenant_partitions table
            opts.Policies.PartitionMultiTenantedDocumentsUsingMartenManagement("tenants");
        });

        #endregion

#endif




    }

    [Fact]
    public void exempt_from_partitioning_through_attribute_usage()
    {
        var mapping = theStore.Options.Storage.MappingFor(typeof(DocThatShouldBeExempted1));
        mapping.DisablePartitioningIfAny.ShouldBeTrue();

        var table = new DocumentTable(mapping);
        table.Partitioning.ShouldBeNull();
    }

    [Fact]
    public void exempt_from_partitioning_through_fluent_interface_usage()
    {
        var mapping = theStore.Options.Storage.MappingFor(typeof(DocThatShouldBeExempted2));
        mapping.DisablePartitioningIfAny.ShouldBeTrue();

        var table = new DocumentTable(mapping);
        table.Partitioning.ShouldBeNull();
    }
}

#region sample_using_donotpartitionattribute

[DoNotPartition]
public class DocThatShouldBeExempted1
{
    public Guid Id { get; set; }
}

#endregion

public class DocThatShouldBeExempted2
{
    public Guid Id { get; set; }
}

public class SimpleAggregate : IRevisioned
{
    // This will be the aggregate version
    public int Version { get; set; }

    public Guid Id { get; set; }

    public int ACount { get; set; }
    public int BCount { get; set; }
    public int CCount { get; set; }
    public int DCount { get; set; }
    public int ECount { get; set; }

    public void Apply(RandomEvent _)
    {
        ACount++;
    }

    public void Apply(BEvent _)
    {
        BCount++;
    }

    public void Apply(CEvent _)
    {
        CCount++;
    }

    public void Apply(DEvent _)
    {
        DCount++;
    }

    public void Apply(EEvent _)
    {
        ECount++;
    }
}

public class BEvent{}
public class CEvent{}
public class DEvent{}
public class EEvent{}
