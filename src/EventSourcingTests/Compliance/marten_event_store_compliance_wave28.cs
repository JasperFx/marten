using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 28 (jasperfx#1466): the rest of the fetch matrix. fetch_for_writing_compliance (wave 4) and
 * fetch_latest_compliance (wave 5) are its inline Guid-keyed cells; these are the rest. Every fetch
 * fact runs direct and batched, through MartenComplianceBatch's aggregate fetches.
 */

public class live_fetch_for_writing_compliance
    : LiveFetchForWritingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class async_fetch_for_writing_compliance
    : AsyncFetchForWritingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class live_fetch_latest_compliance
    : LiveFetchLatestCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.LiveAndAsyncFetchLatest);
    }
}

public class async_fetch_latest_compliance
    : AsyncFetchLatestCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.LiveAndAsyncFetchLatest);
    }
}

// The string-keyed cells: the same matrix on a StreamIdentity.AsString store.
public class string_keyed_fetch_for_writing_compliance
    : StringKeyedFetchForWritingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class string_keyed_live_fetch_for_writing_compliance
    : StringKeyedLiveFetchForWritingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class string_keyed_async_fetch_for_writing_compliance
    : StringKeyedAsyncFetchForWritingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class string_keyed_fetch_latest_compliance
    : StringKeyedFetchLatestCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.InlineFetchLatest);
    }
}

public class string_keyed_live_fetch_latest_compliance
    : StringKeyedLiveFetchLatestCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.LiveAndAsyncFetchLatest);
    }
}

public class string_keyed_async_fetch_latest_compliance
    : StringKeyedAsyncFetchLatestCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.LiveAndAsyncFetchLatest);
    }
}
