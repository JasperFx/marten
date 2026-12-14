using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Exceptions;
using Marten.Storage;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace MultiTenancyTests;

/// <summary>
///     #6245: on <c>MultiTenantedWithSingleServer</c>, the read-only tenant lookup from #5402 missed a tenant mapped
///     with <c>InDatabaseNamed</c>, the databases never said which tenants they held, and the only ways to learn it, or
///     to ask whether a tenant lives in a database, created databases.
/// </summary>
[Collection("multi-tenancy")]
public class single_server_tenant_lookup_without_provisioning: IAsyncLifetime
{
    private const string Acme = "t6245_acme";
    private const string Globex = "t6245_globex";
    private const string Initech = "t6245_initech";
    private const string Shared = "t6245_shared";
    private const string Typo = "t6245_typo";
    private const string Typo2 = "t6245_typo2";
    private const string Dynamic = "t6245_dynamic";

    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        foreach (var name in new[] { Acme, Globex, Initech, Shared, Typo, Typo2, Dynamic })
        {
            await DropDatabaseIfExists(name);
        }

        _store = buildStore();
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
    }

    private static DocumentStore buildStore()
    {
        return DocumentStore.For(opts =>
        {
            opts.MultiTenantedWithSingleServer(ConnectionSource.ConnectionString, t =>
            {
                t.WithTenants(Acme, Globex).InDatabaseNamed(Shared);
                t.WithTenants(Initech);
            });
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.DisableNpgsqlLogging = true;
            opts.RegisterDocumentType<Target>();
        });
    }

    [Fact]
    public async Task finds_a_mapped_tenant_once_its_database_is_built_for_another_tenant()
    {
        // Builds t6245_shared for globex only
        await using (var globex = _store.LightweightSession(Globex))
        {
            globex.Store(Target.Random());
            await globex.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var token = TestContext.Current.CancellationToken;

        // Used to look for a cached database whose identifier was the tenant id, so these answered null
        (await _store.Options.Tenancy.TryFindDatabase(Acme))!.Identifier.ShouldBe(Shared);
        (await ((IEventStore)_store).FindDatabaseForTenantAsync(Acme, token))!.Identifier.ShouldBe(Shared);

        // ...and this threw UnknownTenantIdException
        var databases = await _store.Advanced.QueryAcrossAllDatabasesAsync<string>(
            (_, database, _) => Task.FromResult<IReadOnlyList<string>>([database.Identifier]), 1, token, Acme);
        databases.ShouldBe([Shared]);
    }

    [Fact]
    public async Task finds_a_mapped_tenant_whose_database_exists_but_was_not_built_by_this_process()
    {
        // An earlier process created t6245_shared
        await using (var earlier = buildStore())
        {
            await using var session = earlier.LightweightSession(Globex);
            session.Store(Target.Random());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        (await DatabaseExists(Shared)).ShouldBeTrue();

        (await _store.Options.Tenancy.TryFindDatabase(Acme))!.Identifier.ShouldBe(Shared);
        (await _store.Options.Tenancy.TryFindDatabase(Shared))!.Identifier.ShouldBe(Shared);

        // The lookup built t6245_shared, and nothing else
        (await DatabaseExists(Initech)).ShouldBeFalse();
    }

    [Fact]
    public async Task answers_null_for_a_mapped_tenant_whose_database_does_not_exist_and_creates_nothing()
    {
        (await _store.Options.Tenancy.TryFindDatabase(Acme)).ShouldBeNull();
        (await _store.Options.Tenancy.TryFindDatabase(Initech)).ShouldBeNull();
        (await _store.Options.Tenancy.TryFindDatabase(Typo)).ShouldBeNull();

        (await DatabaseExists(Shared)).ShouldBeFalse();
        (await DatabaseExists(Initech)).ShouldBeFalse();
        (await DatabaseExists(Typo)).ShouldBeFalse();
    }

    [Fact]
    public async Task every_database_says_which_tenants_it_holds()
    {
        var databases = await _store.Storage.AllDatabases();

        databases.Select(x => x.Identifier).OrderBy(x => x).ShouldBe([Initech, Shared]);
        databases.Single(x => x.Identifier == Shared).TenantIdsSnapshot.ShouldBe([Acme, Globex]);
        databases.Single(x => x.Identifier == Initech).TenantIdsSnapshot.ShouldBe([Initech]);
    }

    [Fact]
    public async Task a_dynamic_tenant_is_added_to_its_database_once_resolved()
    {
        await using (var session = _store.LightweightSession(Dynamic))
        {
            session.Store(Target.Random());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var description = await _store.Options.Tenancy.DescribeDatabasesAsync(TestContext.Current.CancellationToken);
        description.Databases.Single(x => x.DatabaseName == Dynamic).TenantIds.ShouldBe([Dynamic]);
        description.Databases.Single(x => x.DatabaseName == Shared).TenantIds.ShouldBe([Acme, Globex]);

        var tenancy = (ISingleServerMultiTenancy)_store.Options.Tenancy;
        tenancy.TenantsByDatabase()[Dynamic].ShouldBe([Dynamic]);
    }

    [Fact]
    public async Task tenants_by_database_lists_the_configured_tenants_without_creating_a_database()
    {
        var tenancy = (ISingleServerMultiTenancy)_store.Options.Tenancy;

        var tenants = tenancy.TenantsByDatabase();

        tenants.Keys.OrderBy(x => x).ShouldBe([Initech, Shared]);
        tenants[Shared].ShouldBe([Acme, Globex]);
        tenants[Initech].ShouldBe([Initech]);

        (await DatabaseExists(Shared)).ShouldBeFalse();
        (await DatabaseExists(Initech)).ShouldBeFalse();
    }

    [Fact]
    public async Task asking_whether_a_tenant_lives_in_a_database_creates_nothing()
    {
        await using var session = _store.LightweightSession(Acme);
        var shared = session.Database;

        _store.Options.Tenancy.IsTenantStoredInCurrentDatabase(shared, Globex).ShouldBeTrue();
        _store.Options.Tenancy.IsTenantStoredInCurrentDatabase(shared, Initech).ShouldBeFalse();
        _store.Options.Tenancy.IsTenantStoredInCurrentDatabase(shared, Typo).ShouldBeFalse();

        Should.Throw<InvalidTenantForDatabaseException>(() => session.ForTenant(Typo2));
        session.ForTenant(Globex).TenantId.ShouldBe(Globex);

        (await DatabaseExists(Typo)).ShouldBeFalse();
        (await DatabaseExists(Typo2)).ShouldBeFalse();
        (await DatabaseExists(Initech)).ShouldBeFalse();
    }

    private static async Task DropDatabaseIfExists(string databaseName)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.AdminConnectionString);
        await conn.OpenAsync();
        await conn.KillIdleSessions(databaseName);
        await conn.DropDatabase(databaseName);
    }

    private static async Task<bool> DatabaseExists(string databaseName)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        return await conn.DatabaseExists(databaseName);
    }
}
