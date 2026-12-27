using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 5 enrollments. Same shape as marten_event_store_compliance.cs -- empty subclasses closing
 * the shared suites over Marten's session pair. Separate file only while the suites are in flight
 * upstream; fold into the main enrollment file once the JasperFx package ships them.
 */

public class fetch_latest_compliance
    : FetchLatestCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.InlineFetchLatest);
    }
}

public class stream_archiving_compliance
    : StreamArchivingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     marten#5673 (jasperfx#1014). The hard delete next to its soft sibling above: TombstoneStream
///     removes the stream, its events and their tag rows, backed by DeleteStreamOperation.
/// </summary>
public class stream_tombstoning_compliance
    : StreamTombstoningCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class event_store_explorer_compliance
    : EventStoreExplorerCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class flat_table_projection_compliance
    : FlatTableProjectionCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class string_stream_identity_compliance
    : StringStreamIdentityCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class multi_stream_projection_compliance
    : MultiStreamProjectionCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class snapshot_lifecycle_compliance
    : SnapshotLifecycleCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
