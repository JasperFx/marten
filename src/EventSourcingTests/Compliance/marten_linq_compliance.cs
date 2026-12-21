using JasperFx.Events.ComplianceTests;
using Marten.Testing.Harness;
using Xunit;

namespace EventSourcingTests.Compliance;

/*
 * The shared LINQ suites (jasperfx#1473, JasperFx 3.35.0): the LINQ tests Marten, Polecat and Fisher kept in step by
 * hand, following Marten issue numbers. They share one schema ("compliance_linq") and wipe it before every test, so
 * they sit in the document compliance collection with the other document suites.
 */

[Collection(DocumentComplianceCollection.Name)]
public class linq_where_compliance: LinqWhereCompliance<MartenDocumentComplianceFixture>;

[Collection(DocumentComplianceCollection.Name)]
public class linq_string_compliance: LinqStringCompliance<MartenDocumentComplianceFixture>;

[Collection(DocumentComplianceCollection.Name)]
public class linq_date_compliance: LinqDateCompliance<MartenDocumentComplianceFixture>;

[Collection(DocumentComplianceCollection.Name)]
public class linq_ordering_and_paging_compliance: LinqOrderingAndPagingCompliance<MartenDocumentComplianceFixture>;

[Collection(DocumentComplianceCollection.Name)]
public class linq_select_compliance: LinqSelectCompliance<MartenDocumentComplianceFixture>;

[Collection(DocumentComplianceCollection.Name)]
public class linq_aggregate_compliance: LinqAggregateCompliance<MartenDocumentComplianceFixture>;

[Collection(DocumentComplianceCollection.Name)]
public class linq_child_collection_compliance: LinqChildCollectionCompliance<MartenDocumentComplianceFixture>;

[Collection(DocumentComplianceCollection.Name)]
public class linq_group_by_compliance: LinqGroupByCompliance<MartenDocumentComplianceFixture>;

[Collection(DocumentComplianceCollection.Name)]
public class linq_join_compliance: LinqJoinCompliance<MartenDocumentComplianceFixture>;
