using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

#region Identity map for aggregates axis (jasperfx#1525, jasperfx#1530)

// The fetch suites and the write cache suite again with Events.UseIdentityMapForAggregates on: the shape of Marten's
// folding_this_sessions_own_events* tests, and of the identity-map rows of reading_after_fetch_for_writing_in_the_same_session.
public class identity_map_for_aggregates_fetch_latest_compliance
    : FetchLatestCompliance<MartenIdentityMapForAggregatesComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.InlineFetchLatest);
    }
}

public class identity_map_for_aggregates_live_fetch_latest_compliance
    : LiveFetchLatestCompliance<MartenIdentityMapForAggregatesComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.LiveAndAsyncFetchLatest);
    }
}

public class identity_map_for_aggregates_async_fetch_latest_compliance
    : AsyncFetchLatestCompliance<MartenIdentityMapForAggregatesComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.LiveAndAsyncFetchLatest);
    }
}

public class identity_map_for_aggregates_string_keyed_fetch_latest_compliance
    : StringKeyedFetchLatestCompliance<MartenIdentityMapForAggregatesComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.InlineFetchLatest);
    }
}

public class identity_map_for_aggregates_fetch_for_writing_compliance
    : FetchForWritingCompliance<MartenIdentityMapForAggregatesComplianceFixture, IDocumentOperations, IQuerySession>;

public class identity_map_for_aggregates_aggregate_write_cache_compliance
    : AggregateWriteCacheCompliance<MartenIdentityMapForAggregatesComplianceFixture, IDocumentOperations, IQuerySession>;

#endregion

#region Projection rollouts (jasperfx#1504, marten#6477)

// Enrolled behind SupportsProjectionRollouts, which stays false on MartenComplianceFixture until Marten stores rollouts
// (marten#6421), so every fact skips. Turning the flag on is all that marten#6421 has to do here.
public class projection_rollout_compliance
    : ProjectionRolloutCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

#endregion
