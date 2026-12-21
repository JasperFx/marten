using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 28 (jasperfx#1466): the rest of the fetch matrix. fetch_for_writing_compliance (wave 4) and
 * fetch_latest_compliance (wave 5) are its inline cells; these are the live and async ones. Every fetch
 * fact runs direct and batched, through MartenComplianceBatch's aggregate fetches.
 */

public class live_fetch_for_writing_compliance
    : LiveFetchForWritingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class async_fetch_for_writing_compliance
    : AsyncFetchForWritingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class live_fetch_latest_compliance
    : LiveFetchLatestCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class async_fetch_latest_compliance
    : AsyncFetchLatestCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
