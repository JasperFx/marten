using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

/// <summary>
/// jasperfx#1573: which documents of a later stage each row of <see cref="RebuildOutputTable" /> goes to, as the reading
/// member's own grouping says. The first three columns are the reader's shard, tenant and identity, and the rest is the
/// output. Emptied when the composite's rebuild is complete.
/// </summary>
internal class RebuildInputTable: Table
{
    public const string Name = "mt_rebuild_input";

    public RebuildInputTable(EventGraph eventGraph): base(new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        foreach (var index in eventGraph.IgnoredIndexes)
            IgnoredIndexes.Add(index);

        AddColumn("shard_name", "varchar").NotNull().AsPrimaryKey();
        AddColumn("tenant_id", "varchar").NotNull().AsPrimaryKey();
        AddColumn("identity", "varchar").NotNull().AsPrimaryKey();
        AddColumn("from_shard", "varchar").NotNull().AsPrimaryKey();
        AddColumn("from_tenant_id", "varchar").NotNull().AsPrimaryKey();
        AddColumn("from_identity", "varchar").NotNull().AsPrimaryKey();

        AddColumn("position", "bigint").NotNull();
        AddColumn("deleted", "boolean").NotNull();
        AddColumn("deleted_before", "bigint").NotNull().DefaultValue(RebuildOutputTable.Unknown);

        PrimaryKeyName = "pk_mt_rebuild_input";
    }
}
