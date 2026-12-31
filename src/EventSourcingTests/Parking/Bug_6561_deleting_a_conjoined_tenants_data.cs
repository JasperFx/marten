using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Schema;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Parking;

/// <summary>
///     #6561: with conjoined tenancy, <c>DeleteAllTenantDataAsync(tenantId)</c> deleted the tenant's events and
///     streams but left its slice index rows, slice index marks, parked identities and rebuild plans. The slice index
///     then pointed at events that were gone. They go with the tenant now, and the other tenant's rows stay. The
///     tenant's marks of a stored-event rewrite or a projection backfill stay too, as they do when all event data is
///     deleted: the sequence is shared by every tenant and doesn't restart.
/// </summary>
public class Bug_6561_deleting_a_conjoined_tenants_data: OneOffConfigurationsContext
{
    private const string Projection = "IndexedAccount";
    private const string Shard = "IndexedAccount:All";

    private static readonly string SliceIndexMark = SliceIndexMarks.KeyFor(Projection, 1);
    private const string RewriteMark = "rewrite:RenameCustomers";

    // marten#6551: EventRangeMarks.SilentReplayKey of the tenant's shard
    private const string SilentReplayMark = "silent-replay:IndexedAccount:All";

    private readonly List<(string Tenant, Guid Account)> _poisoned = new();

    public override async ValueTask DisposeAsync()
    {
        foreach (var (tenant, account) in _poisoned) LedgerPoison.Off(tenant, account);
        await base.DisposeAsync();
    }

    private IEventDatabase Database => (IEventDatabase)theStore.Storage.Database;

    private async Task<long> countAsync(string table, string tenantId)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = conn.CreateCommand();
        command.CommandText = $"select count(*) from {SchemaName}.{table} where tenant_id = @tenant";
        command.Parameters.AddWithValue("tenant", tenantId);
        return (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    private async Task executeAsync(string sql, string tenantId)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("tenant", tenantId);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    // A rebuild by identity that was planned for the tenant and not finished
    private async Task planARebuildAsync(string tenantId)
    {
        await executeAsync(
            $"insert into {SchemaName}.{RebuildPlanTable.Name} (shard_name, tenant_id, ceiling, status) values ('{Shard}', @tenant, 10, 'running'); " +
            $"insert into {SchemaName}.{RebuildQueueTable.Name} (shard_name, tenant_id, ordinal, stream_id) values ('{Shard}', @tenant, 1, 'one')",
            tenantId);
    }

    private async Task<(long Parked, long SliceIndex, long Plans, long Queue)> rowsOfAsync(string tenantId)
        => (await countAsync(ParkedIdentitiesTable.Name, tenantId),
            await countAsync(SliceIndexTable.NameFor(Projection, 1), tenantId),
            await countAsync(RebuildPlanTable.Name, tenantId),
            await countAsync(RebuildQueueTable.Name, tenantId));

    [Fact]
    public async Task deleting_one_tenants_data_takes_its_index_marks_parks_and_plans_and_leaves_the_others()
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Schema.For<AccountTotal>().MultiTenanted();
            opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Park;
            opts.Projections.Add(new IndexedAccountProjection(), ProjectionLifecycle.Async);
            opts.Projections.SlowPollingTime = 100.Milliseconds();
            opts.Projections.FastPollingTime = 50.Milliseconds();
        });

        var account = Guid.NewGuid();

        async Task postAsync(string tenantId, object body)
        {
            await using var session = theStore.LightweightSession(tenantId);
            session.Events.StartStream(Guid.NewGuid(), body);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // Both tenants park the same account, and both have slice index rows for it
        foreach (var tenant in new[] { "red", "blue" })
        {
            LedgerPoison.On(tenant, account);
            _poisoned.Add((tenant, account));
            await postAsync(tenant, new AccountPosted(account));
            await postAsync(tenant, new AccountBroken(account));
        }

        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();
            await theStore.WaitForNonStaleProjectionDataAsync(60.Seconds());
            await daemon.StopAllAsync();
        }

        foreach (var tenant in new[] { "red", "blue" })
        {
            await planARebuildAsync(tenant);
            await Database.SetEventRangeMarkAsync(SliceIndexMark, tenant, 3, TestContext.Current.CancellationToken);
            await Database.SetEventRangeMarkAsync(RewriteMark, tenant, 4, TestContext.Current.CancellationToken);
            await Database.SetEventRangeMarkAsync(SilentReplayMark, tenant, 5, TestContext.Current.CancellationToken);
        }

        // The store-wide mark of the index is the one a conjoined store's shard writes
        await Database.SetEventRangeMarkAsync(SliceIndexMark, null, 2, TestContext.Current.CancellationToken);

        (await rowsOfAsync("red")).ShouldBe((1L, 2L, 1L, 1L));
        (await rowsOfAsync("blue")).ShouldBe((1L, 2L, 1L, 1L));

        await theStore.Advanced.DeleteAllTenantDataAsync("red", TestContext.Current.CancellationToken);

        (await rowsOfAsync("red")).ShouldBe((0L, 0L, 0L, 0L));
        (await Database.FetchEventRangeMarkAsync(SliceIndexMark, "red", TestContext.Current.CancellationToken))
            .ShouldBeNull();
        (await Database.FetchEventRangeMarkAsync(SilentReplayMark, "red", TestContext.Current.CancellationToken))
            .ShouldBeNull();

        // A rewrite's mark of the tenant stays, as it does when all event data is deleted
        (await Database.FetchEventRangeMarkAsync(RewriteMark, "red", TestContext.Current.CancellationToken))
            .ShouldBe(4);

        // The other tenant keeps everything, and so does the store-wide mark
        (await rowsOfAsync("blue")).ShouldBe((1L, 2L, 1L, 1L));
        (await Database.FetchEventRangeMarkAsync(SliceIndexMark, "blue", TestContext.Current.CancellationToken))
            .ShouldBe(3);
        (await Database.FetchEventRangeMarkAsync(RewriteMark, "blue", TestContext.Current.CancellationToken))
            .ShouldBe(4);
        (await Database.FetchEventRangeMarkAsync(SilentReplayMark, "blue", TestContext.Current.CancellationToken))
            .ShouldBe(5);
        (await Database.FetchEventRangeMarkAsync(SliceIndexMark, null, TestContext.Current.CancellationToken))
            .ShouldBe(2);
    }
}
