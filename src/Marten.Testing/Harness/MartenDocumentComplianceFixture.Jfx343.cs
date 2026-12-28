using JasperFx.Events.ComplianceTests;
using Marten.Schema;
using Marten.Storage;
using Marten.Storage.Metadata;

namespace Marten.Testing.Harness;

/// <summary>
///     jasperfx#1562: the flags and seams of the shared document facts that came with JasperFx 3.43.
/// </summary>
public partial class MartenDocumentComplianceFixture
{
    // ---- item 3: list-partitioned conjoined documents --------------------------------------------------------------

    /// <summary>
    ///     Marten keeps a conjoined table list-partitioned by tenant id with
    ///     <c>MultiTenantedWithPartitioning(x =&gt; x.ByList()...)</c>; a tenant with no partition of its own lands in
    ///     the default partition Weasel creates.
    /// </summary>
    public override bool SupportsListPartitionedConjoinedDocuments => true;

    // ---- item 7: LINQ --------------------------------------------------------------------------------------------

    public override bool SupportsAnonymousTypeGroupByProjections => true;

    public override bool SupportsUnguardedReadsOfAnUnmatchedJoinSide => true;

    public override bool SupportsChainedWheresOnAJoinedSource => true;

    /// <summary>
    ///     What <c>Policies.AllDocumentsAreMultiTenantedWithPartitioning(x =&gt; x.ByList()...,
    ///     PrimaryKeyTenancyOrdering.Id_Then_TenantId)</c> does to one mapping, the shape of
    ///     <c>conjoined_multi_tenancy_with_partitioning</c>.
    /// </summary>
    private static void partitionByTenantList(DocumentMapping mapping, DocumentComplianceConfig config)
    {
        mapping.PrimaryKeyTenancyOrdering = PrimaryKeyTenancyOrdering.Id_Then_TenantId;

        var list = new PartitioningExpression(mapping, [TenantIdColumn.Name]).ByList();
        foreach (var tenantId in config.ListPartitionTenants)
        {
            list.AddPartition(tenantId, tenantId);
        }
    }
}

/// <summary>
///     jasperfx#1562: the document fixture with every conjoined document table list-partitioned by tenant, in a schema
///     of its own.
/// </summary>
public class MartenListPartitionedDocumentComplianceFixture: MartenDocumentComplianceFixture
{
    public override bool ListPartitionedConjoinedDocumentsAxis => true;
}
