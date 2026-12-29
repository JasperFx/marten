using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

/// <summary>
/// marten#6212 / jasperfx#1321: the work queue of a rebuild by identity, one row per identity still to
/// rebuild, keyed for paging by (shard, tenant, ordinal). The ordinal is the identity's place in the seeded order,
/// newest latest event first.
/// </summary>
/// <remarks>
/// <para>
/// Written by <c>RebuildByIdentitySource</c> (marten#6518), which deletes a row in the transaction that writes its
/// document and reads the queue in the order of this key; see <c>RebuildByIdentityStorage</c> and
/// <see cref="RebuildPlanTable" />.
/// </para>
/// <para>
/// <c>stream_id</c> is <c>varchar</c> for Guid and string stream identity alike, as Fisher's queue and Marten's own
/// <c>mt_parked_identities.identity</c> store it, so the table's shape never depends on configuration (#5309). It
/// holds the text of whatever the projection's identities are, a stream's id or a DCB tag's value (jasperfx#1570). The
/// same shape as Polecat's (polecat#1167) and Fisher's (fisher#708).
/// </para>
/// </remarks>
internal class RebuildQueueTable: Table
{
    public const string Name = "mt_rebuild_queue";

    public RebuildQueueTable(EventGraph eventGraph): base(new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        foreach (var index in eventGraph.IgnoredIndexes)
            IgnoredIndexes.Add(index);

        AddColumn("shard_name", "varchar").NotNull().AsPrimaryKey();
        AddColumn("tenant_id", "varchar").NotNull().AsPrimaryKey();
        AddColumn("ordinal", "bigint").NotNull().AsPrimaryKey();

        AddColumn("stream_id", "varchar").NotNull();
        AddColumn("status", "varchar(20)").NotNull().DefaultValueByString("pending");
        AddColumn("attempts", "integer").NotNull().DefaultValueByExpression("0");
        AddColumn("last_error", "text").AllowNulls();

        PrimaryKeyName = "pk_mt_rebuild_queue";
    }
}
