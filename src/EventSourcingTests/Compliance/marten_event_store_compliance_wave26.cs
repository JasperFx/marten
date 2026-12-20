using JasperFx.Events.ComplianceTests;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 26 -- DateOnly ids (JasperFx 3.32, jasperfx#1453 / marten#6341).
 *
 * DcbDateOnlyTagCompliance is excused in compliance_suite_inventory until jasperfx#1457 ships; its facts are covered by
 * EventSourcingTests.Dcb.date_only_tags in both TagTables and HStore modes.
 */

/// <summary>
///     #6341. Documents keyed by a <c>DateOnly</c>, raw and as a strong-typed <c>ComplianceLedgerDay(DateOnly)</c>.
/// </summary>
public class date_only_id_document_compliance: DateOnlyIdDocumentCompliance<MartenDocumentComplianceFixture>;
