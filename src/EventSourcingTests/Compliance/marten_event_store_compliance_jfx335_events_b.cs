using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

// jasperfx#1472: the DCB tag lifecycle (tombstones, archiving, assignment, compaction, explicit registration) and the
// DCB under conjoined tenancy. They are meant to replace Marten's own copies once JasperFx 3.35.0 ships: the
// observable facts of Bug_6035_tombstone_erases_dcb_tag_values, Bug_6078_operations_move_dcb_tag_versions,
// deleting_tagged_events, explicit_tag_type_registration, conjoined_tenancy_dcb_tag_tests and
// Bug_6080_assign_tag_where_stays_in_its_tenant.
public class dcb_tag_lifecycle_compliance
    : DcbTagLifecycleCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class dcb_conjoined_tenancy_compliance
    : DcbConjoinedTenancyCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
