using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Daemon;
using Marten.Events.Daemon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Marten.Testing.Harness;

/// <summary>
///     marten#6477: the flags and seams of the shared suites that came with JasperFx 3.39.
/// </summary>
public partial class MartenComplianceFixture
{
    // ---- jasperfx#1532: the parked-identities and high-water health checks ----------------------------------------

    /// <summary>
    ///     <c>AddMartenParkedIdentitiesHealthCheck()</c> registers the shared <see cref="ParkedIdentityHealthCheck" />.
    /// </summary>
    public override bool SupportsParkedIdentityHealthCheck => true;

    /// <summary>
    ///     The registration <c>AddMartenParkedIdentitiesHealthCheck()</c> itself adds, read back from the health check
    ///     options, so the suite runs exactly what an application registers.
    /// </summary>
    public override HealthCheckRegistration ParkedIdentityHealthCheckRegistration()
    {
        var services = new ServiceCollection();
        services.AddHealthChecks().AddMartenParkedIdentitiesHealthCheck();

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single();
    }

    /// <summary>
    ///     <c>AddMartenHighWaterHealthCheck()</c> is the shared <see cref="HighWaterMarkHealthCheck" /> over Marten's own
    ///     reading of its high-water rows.
    /// </summary>
    public override bool SupportsHighWaterMarkHealthCheck => true;

    /// <summary>
    ///     The registration <c>AddMartenHighWaterHealthCheck&lt;TStore&gt;()</c> adds, for the default store's service, with
    ///     a tracker of its own.
    /// </summary>
    public override HealthCheckRegistration HighWaterMarkHealthCheckRegistration(HighWaterMarkHealthSettings settings)
        => HighWaterHealthCheckExtensions.CreateHighWaterHealthCheckRegistration<IDocumentStore>(
            HighWaterMarkHealthCheck.DefaultName,
            new HighWaterHealthCheckExtensions.HighWaterHealthCheckSettings(settings.StaleThreshold, settings.MinimumGap,
                settings.AutoRestart));

    // ---- jasperfx#1524: ProjectLatestForCommit ---------------------------------------------------------------------

    /// <summary>
    ///     Marten refuses <c>ProjectLatestForCommit</c> under <c>EventAppendMode.Quick</c>, where the database assigns the
    ///     versions at commit, so the quick append axis leaves the facts out.
    /// </summary>
    public override bool SupportsProjectLatestForCommit => AppendModeAxis != EventAppendMode.Quick;

    public override ValueTask<T?> ProjectLatestForCommitAsync<T>(IDocumentOperations session, object streamId,
        CancellationToken token) where T : class
        => streamId switch
        {
            Guid id => session.Events.ProjectLatestForCommit<T>(id, token),
            string key => session.Events.ProjectLatestForCommit<T>(key, token),
            _ => throw new ArgumentOutOfRangeException(nameof(streamId),
                $"A Marten stream is identified by a Guid or a string, not a {streamId.GetType().Name}")
        };

    public override void EjectAllPendingChanges(IDocumentOperations session)
        => ((IDocumentSession)session).EjectAllPendingChanges();

    // ---- jasperfx#1531: holding a save at its commit point ---------------------------------------------------------

    public override bool SupportsHoldingASaveAtCommit => true;

    /// <summary>
    ///     An <see cref="ITransactionParticipant" />, which Marten runs inside the save's transaction just before it
    ///     commits, so everything the save wrote holds its locks while the hold waits.
    /// </summary>
    public override void HoldSaveAtCommit(IDocumentOperations session, ComplianceCommitHold hold)
        => ((ITransactionParticipantRegistrar)session).AddTransactionParticipant(new CommitHoldParticipant(hold));

    private sealed class CommitHoldParticipant(ComplianceCommitHold hold): ITransactionParticipant
    {
        public Task BeforeCommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            CancellationToken token) => hold.WaitAtCommitAsync(token);
    }

    // ---- jasperfx#1525: reading again in the session that fetched for writing -------------------------------------

    public override bool SupportsIdentitySessions => true;

    public override IDocumentOperations OpenIdentitySession() => _store.IdentitySession();

    /// <summary>
    ///     <c>Events.UseIdentityMapForAggregates</c>, replayed from <c>ComplianceStoreConfig.UseIdentityMapForAggregates</c>
    ///     in <c>BuildStoreAsync</c>.
    /// </summary>
    public override bool SupportsIdentityMapForAggregates => true;

    // ---- jasperfx#1526: tag value types, checked by EventRegistry ------------------------------------------------

    public override bool SupportsTagValueTypeValidation => true;

    public override EventRegistry CreateUnconfiguredEventRegistry() => new StoreOptions().EventGraph;

    // ---- jasperfx#1527: single-tag projections in composites, and rebuilding an async one -------------------------

    public override bool SupportsSingleTagProjectionsInComposites => true;

    public override bool SupportsSingleTagRebuildOfAsyncProjections => true;

    // ---- jasperfx#1528: compaction refused while an async shard is behind (marten#6050) ---------------------------

    public override bool SupportsCompactionGuardForAsyncShards => true;

    // ---- jasperfx#1534: one query over every tenant in every database ---------------------------------------------

    public override bool SupportsQueryAcrossConjoinedTenants => true;

    public override async Task<IReadOnlyList<T>> QueryAllTenantsAcrossDatabasesAsync<T>(
        JasperFx.Events.Documents.IDocumentReadOperations session, CancellationToken token)
        => await ((IQuerySession)session).Query<T>().Where(x => x.AnyTenant()).ToListAsync(token).ConfigureAwait(false);

    public override async Task<IReadOnlyList<T>> QueryTenantsAcrossDatabasesAsync<T>(
        JasperFx.Events.Documents.IDocumentReadOperations session, string[] tenantIds, CancellationToken token)
        => await ((IQuerySession)session).Query<T>().Where(x => x.TenantIsOneOf(tenantIds)).ToListAsync(token)
            .ConfigureAwait(false);

    // ---- jasperfx#1493: what a hosted daemon logs ---------------------------------------------------------------

    /// <summary>
    ///     <c>StartCoordinatorHostAsync</c> adds the suite's <c>LoggerProvider</c> to the host's logging, and Marten's
    ///     daemon logs through the host's <c>ILoggerFactory</c>.
    /// </summary>
    public override bool SupportsCoordinatorHostLogging => true;

    // ---- jasperfx#1530: the aggregate write cache on every fetch path ---------------------------------------------

    public override bool SupportsCachingLiveAggregatesForWriting => true;

    /// <summary>A live fetch for writing leaves an archived stream's events out.</summary>
    public override bool ExcludesArchivedEventsFromLiveFetchesForWriting => true;

    public override bool SupportsCachingExpectedVersionFetchesForWriting => true;

    public override bool SupportsCachingExclusiveFetchesForWriting => true;

    public override bool SupportsCachingBatchedFetchesForWriting => true;

    public override bool SupportsCachingFetchManyForWriting => true;

    public override bool SupportsWriteCacheWriteBackOnCommit => true;

    /// <summary>
    ///     A lightweight session holds no lock and no open transaction when a plain <c>FetchForWriting</c> takes the
    ///     cache, so a commit from another session can run in between. jasperfx#1530 asked Marten to try it
    ///     (marten#6477): on, and its facts pass on Marten.
    /// </summary>
    public override bool SupportsWriteCacheInterleaving => true;

    // ---- jasperfx#1529: C# unions (the facts compile on net11.0 only) ---------------------------------------------

    public override bool SupportsUnionTypes => true;
}

/// <summary>jasperfx#1525: the fetch suites again with <c>Events.UseIdentityMapForAggregates</c> on.</summary>
public class MartenIdentityMapForAggregatesComplianceFixture: MartenComplianceFixture
{
    public override bool UseIdentityMapForAggregatesAxis => true;
}
