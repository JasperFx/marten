using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Transactions;
using JasperFx;
using JasperFx.Events;
using Marten;
using Marten.Exceptions;
using Marten.Services;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace MultiTenancyTests;

public class TenantlessNote
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
}

public class TenantlessConjoinedNote
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
}

public record TenantlessSomethingHappened(string Text);

/// <summary>
///     #6244: <c>MultiTenantedWithSingleServer</c> turns default-tenant usage off, and a session opened without a
///     tenant is refused with <see cref="DefaultTenantUsageDisabledException" />. It used to be refused only until the
///     store had resolved its first tenant. After that, <c>Tenancy.Default</c> answered with one of the resolved
///     tenants, picked from an <c>ImHashMap</c> in hash order, and the tenant-less session read and wrote that
///     tenant's database as that tenant.
/// </summary>
[Collection("multi-tenancy")]
public class single_server_refuses_tenantless_sessions: IAsyncLifetime
{
    private const string Acme = "t6244_acme";
    private const string Globex = "t6244_globex";
    private const string Shared = "t6244_shared";

    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        await DropDatabaseIfExists(Shared);

        _store = buildStore(t => t.WithTenants(Acme, Globex));
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
    }

    private static DocumentStore buildStore(Action<ISingleServerMultiTenancy> configure)
    {
        return DocumentStore.For(opts =>
        {
            opts.MultiTenantedWithSingleServer(ConnectionSource.ConnectionString, configure);
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.DisableNpgsqlLogging = true;

            opts.Schema.For<TenantlessNote>();
            opts.Schema.For<TenantlessConjoinedNote>().MultiTenanted();
            opts.Events.AddEventType<TenantlessSomethingHappened>();
        });
    }

    public static IEnumerable<object[]> TenantlessSessions()
    {
        foreach (var resolveATenantFirst in new[] { false, true })
        {
            foreach (var session in new[]
                     {
                         "LightweightSession", "IdentitySession", "DirtyTrackedSession", "QuerySession",
                         "LightweightSession(SessionOptions)", "OpenSession(SessionOptions)",
                         "LightweightSerializableSessionAsync", "IdentitySerializableSessionAsync",
                         "DirtyTrackedSerializableSessionAsync", "QuerySerializableSessionAsync"
                     })
            {
                yield return [session, resolveATenantFirst];
            }
        }
    }

    private static async Task<IQuerySession> openTenantless(IDocumentStore store, string session)
    {
        return session switch
        {
            "LightweightSession" => store.LightweightSession(),
            "IdentitySession" => store.IdentitySession(),
            "DirtyTrackedSession" => store.DirtyTrackedSession(),
            "QuerySession" => store.QuerySession(),
            "LightweightSession(SessionOptions)" => store.LightweightSession(new SessionOptions()),
            "OpenSession(SessionOptions)" => store.OpenSession(new SessionOptions()),
            "LightweightSerializableSessionAsync" =>
                await store.LightweightSerializableSessionAsync(TestContext.Current.CancellationToken),
            "IdentitySerializableSessionAsync" =>
                await store.IdentitySerializableSessionAsync(TestContext.Current.CancellationToken),
            "DirtyTrackedSerializableSessionAsync" =>
                await store.DirtyTrackedSerializableSessionAsync(TestContext.Current.CancellationToken),
            "QuerySerializableSessionAsync" =>
                await store.QuerySerializableSessionAsync(TestContext.Current.CancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(session), session)
        };
    }

    private async Task writeAsTenant(string tenantId)
    {
        await using var session = _store.LightweightSession(tenantId);
        session.Store(new TenantlessNote { Id = Guid.NewGuid(), Text = tenantId });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(TenantlessSessions))]
    public async Task a_session_with_no_tenant_is_refused(string session, bool resolveATenantFirst)
    {
        if (resolveATenantFirst)
        {
            await writeAsTenant(Acme);
            await writeAsTenant(Globex);
        }

        // Before the fix, the asynchronous factories threw NullReferenceException before any tenant was resolved,
        // and every factory opened on one of the resolved tenants' databases afterwards
        await Should.ThrowAsync<DefaultTenantUsageDisabledException>(async () =>
        {
            await using var opened = await openTenantless(_store, session);
        });
    }

    [Fact]
    public async Task a_session_that_names_its_tenant_still_opens()
    {
        await writeAsTenant(Acme);

        await using var session = _store.QuerySession(Acme);
        session.TenantId.ShouldBe(Acme);
        session.Database.Identifier.ShouldBe(Acme);
    }

    [Fact]
    public async Task tenantless_document_writes_never_reach_a_tenant_database()
    {
        await writeAsTenant(Acme);

        var id = Guid.NewGuid();
        await Should.ThrowAsync<DefaultTenantUsageDisabledException>(async () =>
        {
            await using var session = _store.LightweightSession();
            session.Store(new TenantlessNote { Id = id, Text = "no tenant" });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        });

        await using var acme = _store.QuerySession(Acme);
        (await acme.LoadAsync<TenantlessNote>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task tenantless_conjoined_document_writes_never_reach_a_tenant_database()
    {
        await writeAsTenant(Acme);

        var id = Guid.NewGuid();
        await Should.ThrowAsync<DefaultTenantUsageDisabledException>(async () =>
        {
            await using var session = _store.LightweightSession();
            session.Store(new TenantlessConjoinedNote { Id = id, Text = "no tenant" });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        });

        await using var acme = _store.QuerySession(Acme);
        (await acme.LoadAsync<TenantlessConjoinedNote>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task tenantless_event_appends_never_reach_a_tenant_database()
    {
        await writeAsTenant(Acme);

        var streamId = Guid.NewGuid();
        await Should.ThrowAsync<DefaultTenantUsageDisabledException>(async () =>
        {
            await using var session = _store.LightweightSession();
            session.Events.StartStream(streamId, new TenantlessSomethingHappened("no tenant"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        });

        await using var acme = _store.QuerySession(Acme);
        (await acme.Events.FetchStreamStateAsync(streamId, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task tenantless_reads_never_see_a_tenants_data()
    {
        var id = Guid.NewGuid();
        await using (var acme = _store.LightweightSession(Acme))
        {
            acme.Store(new TenantlessNote { Id = id, Text = Acme });
            await acme.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await Should.ThrowAsync<DefaultTenantUsageDisabledException>(async () =>
        {
            await using var session = _store.QuerySession();
            await session.LoadAsync<TenantlessNote>(id, TestContext.Current.CancellationToken);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task tenantless_bulk_inserts_are_refused(bool resolveATenantFirst)
    {
        if (resolveATenantFirst)
        {
            await writeAsTenant(Acme);
        }

        var token = TestContext.Current.CancellationToken;

        await Should.ThrowAsync<DefaultTenantUsageDisabledException>(() =>
            _store.BulkInsertAsync(new[] { new TenantlessNote { Id = Guid.NewGuid() } }, cancellation: token));

        await Should.ThrowAsync<DefaultTenantUsageDisabledException>(() =>
            _store.BulkInsertDocumentsAsync(new object[] { new TenantlessNote { Id = Guid.NewGuid() } },
                cancellation: token));

        await Should.ThrowAsync<DefaultTenantUsageDisabledException>(() =>
            _store.BulkInsertEventsAsync(
                new[] { StreamAction.Start(_store.Events, Guid.NewGuid(), new TenantlessSomethingHappened("bulk")) },
                cancellation: token));

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await Should.ThrowAsync<DefaultTenantUsageDisabledException>(() =>
            _store.BulkInsertEnlistTransactionAsync(new[] { new TenantlessNote { Id = Guid.NewGuid() } },
                Transaction.Current!, cancellation: token));
    }

    [Fact]
    public async Task bulk_inserts_that_name_their_tenant_still_work()
    {
        var id = Guid.NewGuid();
        await _store.BulkInsertAsync(Acme, new[] { new TenantlessNote { Id = id } },
            cancellation: TestContext.Current.CancellationToken);

        await using var acme = _store.QuerySession(Acme);
        (await acme.LoadAsync<TenantlessNote>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    [Fact]
    public async Task there_is_no_default_tenant_to_fall_back_on()
    {
        await writeAsTenant(Acme);

        // MasterTableTenancy.Default and ShardedTenancy.Default throw the same way
        Should.Throw<NotSupportedException>(() => _store.Options.Tenancy.Default);
        Should.Throw<NotSupportedException>(() => _store.Storage.Database);
    }

    [Fact]
    public async Task a_database_named_with_InDatabaseNamed_is_never_taken_for_a_tenant()
    {
        await using var store = buildStore(t => t.WithTenants(Acme, Globex).InDatabaseNamed(Shared));

        // Builds the shared database, which used to cache it as a tenant called "t6244_shared"
        var databases = await store.Storage.AllDatabases();
        var shared = databases.ShouldHaveSingleItem();
        shared.Identifier.ShouldBe(Shared);
        shared.TenantIdsSnapshot.ShouldBe([Acme, Globex]);

        await using (var acme = store.LightweightSession(Acme))
        {
            acme.Store(new TenantlessNote { Id = Guid.NewGuid() });
            await acme.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        Should.Throw<DefaultTenantUsageDisabledException>(() => store.LightweightSession());
        shared.TenantIdsSnapshot.ShouldBe([Acme, Globex]);
    }

    private static async Task DropDatabaseIfExists(string databaseName)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.AdminConnectionString);
        await conn.OpenAsync();
        await conn.KillIdleSessions(databaseName);
        await conn.DropDatabase(databaseName);
    }
}
