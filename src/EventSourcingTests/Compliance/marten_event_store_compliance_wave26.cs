using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 26 -- DateOnly ids and tags (JasperFx 3.32, jasperfx#1453 / marten#6341; JasperFx 3.32.1, jasperfx#1457 and
 * jasperfx#1458).
 */

/// <summary>
///     #6341. Documents keyed by a <c>DateOnly</c>, raw and as a strong-typed <c>ComplianceLedgerDay(DateOnly)</c>.
/// </summary>
public class date_only_id_document_compliance: DateOnlyIdDocumentCompliance<MartenDocumentComplianceFixture>;

/// <summary>
///     #6341 (jasperfx#1453). DateOnly DCB tag values under any culture, read back through the includeTags overload
///     (jasperfx#1457), and a <c>SingleTagProjection</c> keyed by the raw day (jasperfx#1458).
/// </summary>
public class dcb_date_only_tag_compliance
    : DcbDateOnlyTagCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
