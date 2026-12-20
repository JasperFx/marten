using JasperFx.Events.ComplianceTests;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 27 -- binary documents (JasperFx 3.33, marten#6351).
 */

/// <summary>
///     #6351. A document implementing <c>JasperFx.IBinaryDocument</c> gets its payload back on every load.
/// </summary>
public class binary_document_compliance: BinaryDocumentCompliance<MartenDocumentComplianceFixture>;
