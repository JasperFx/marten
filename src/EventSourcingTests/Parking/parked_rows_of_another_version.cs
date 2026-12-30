using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Parking;

public class VersionedLedgerProjection: SingleStreamProjection<GuidLedger, Guid>
{
    public const string ProjectionName = "VersionedLedger";

    public VersionedLedgerProjection(uint version)
    {
        Name = ProjectionName;
        Version = version;
    }
}

/// <summary>
/// Two versions of a projection run side by side, each with documents and parked identities of its own. Rebuilding one
/// has nothing to do with what the other one has parked.
/// </summary>
public class parked_rows_of_another_version: OneOffConfigurationsContext
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private readonly Guid theLedger = Guid.NewGuid();

    public parked_rows_of_another_version()
    {
        // Drops what an earlier run left in the schema, which both versions share
        StoreOptions(_ => { });
    }

    public override async ValueTask DisposeAsync()
    {
        unpoison();
        await base.DisposeAsync();
    }

    private void poison(string tenantId = StorageConstants.DefaultTenantId) => LedgerPoison.On(tenantId, theLedger);

    private void unpoison(string tenantId = StorageConstants.DefaultTenantId) => LedgerPoison.Off(tenantId, theLedger);

    private DocumentStore version(uint version, bool isConjoined = false)
        => SeparateStore(opts =>
        {
            opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Park;
            opts.Projections.SlowPollingTime = 100.Milliseconds();
            opts.Projections.FastPollingTime = 50.Milliseconds();
            opts.Projections.Add(new VersionedLedgerProjection(version), ProjectionLifecycle.Async);
            if (!isConjoined) return;

            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Schema.For<GuidLedger>().MultiTenanted();
        });

    private async Task appendAsync(IDocumentStore store, object[] events, string tenantId = StorageConstants.DefaultTenantId)
    {
        await using var session = store.LightweightSession(tenantId);
        session.Events.Append(theLedger, events);
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task<int?> postingsAsync(IDocumentStore store)
    {
        await using var query = store.QuerySession();
        return (await query.LoadAsync<GuidLedger>(theLedger, Cancellation))?.Postings;
    }

    private static async Task<(uint Version, string Tenant)[]> parkedAsync(DocumentStore store)
        => (await ((IEventDatabase)store.Storage.Database).FetchParkedIdentitiesAsync(
                new ParkedIdentityQuery { ProjectionName = VersionedLedgerProjection.ProjectionName }, Cancellation))
            .Select(x => (x.ProjectionVersion, x.TenantId)).OrderBy(x => x).ToArray();

    private static async Task runAsync(DocumentStore store)
    {
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await store.WaitForNonStaleProjectionDataAsync(60.Seconds());
        await daemon.StopAllAsync();
    }

    [Fact]
    public async Task a_rebuild_of_the_new_version_leaves_them_alone()
    {
        var first = version(1);
        var second = version(2);

        poison();
        await appendAsync(first, [new LedgerOpened("A"), new LedgerPosted(), new LedgerBroken(), new LedgerPosted()]);
        await runAsync(first);
        (await parkedAsync(first)).ShouldBe([(1u, StorageConstants.DefaultTenantId)]);
        var beforeTheFailure = await postingsAsync(first);

        // Version 2 has the fix
        unpoison();
        using (var daemon = await second.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync(VersionedLedgerProjection.ProjectionName, Cancellation);
        }

        (await postingsAsync(second)).ShouldBe(3);

        // Version 1 goes on without the ledger, also after a restart
        await appendAsync(first, [new LedgerPosted()]);
        await runAsync(first);
        (await postingsAsync(first)).ShouldBe(beforeTheFailure);
        (await parkedAsync(first)).ShouldBe([(1u, StorageConstants.DefaultTenantId)]);

        // Until somebody replays it
        using (var daemon = await first.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();
            (await daemon.ReplayParkedIdentityAsync(VersionedLedgerProjection.ProjectionName, null, theLedger,
                Cancellation)).Outcome.ShouldBe(ParkedReplayOutcome.Replayed);
            await daemon.StopAllAsync();
        }

        (await postingsAsync(first)).ShouldBe(4);
        (await parkedAsync(first)).ShouldBeEmpty();
    }

    // A version's own rebuild folds every identity again, so nothing of it stays parked
    [Fact]
    public async Task a_rebuild_clears_the_rows_of_its_own_version()
    {
        var (first, second) = await bothParkedAsync();

        using (var daemon = await second.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync(VersionedLedgerProjection.ProjectionName, Cancellation);
        }

        (await parkedAsync(first)).ShouldBe([(1u, "blue"), (1u, "red")]);
    }

    [Fact]
    public async Task and_so_does_a_rebuild_of_one_tenant()
    {
        var (first, second) = await bothParkedAsync();

        await ((IEventStore<IDocumentOperations, IQuerySession>)second).DeleteProjectionProgressAsync(
            (IEventDatabase)second.Storage.Database, VersionedLedgerProjection.ProjectionName, "red", Cancellation);

        (await parkedAsync(first)).ShouldBe([(1u, "blue"), (1u, "red"), (2u, "blue")]);
    }

    private async Task<(DocumentStore First, DocumentStore Second)> bothParkedAsync()
    {
        var first = version(1, true);
        var second = version(2, true);

        foreach (var tenant in new[] { "red", "blue" })
        {
            poison(tenant);
            await appendAsync(first, [new LedgerOpened(tenant), new LedgerBroken()], tenant);
        }

        await runAsync(first);
        await runAsync(second);
        foreach (var tenant in new[] { "red", "blue" }) unpoison(tenant);

        (await parkedAsync(first)).ShouldBe([(1u, "blue"), (1u, "red"), (2u, "blue"), (2u, "red")]);
        return (first, second);
    }
}
