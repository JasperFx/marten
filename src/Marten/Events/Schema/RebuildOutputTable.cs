using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

/// <summary>
/// jasperfx#1573: what a rebuild by identity made of the documents of a composite's member, one row per document that
/// exists or was deleted, for the members of later stages. Written in the transaction of the page, and emptied when the
/// composite's rebuild is complete.
/// </summary>
/// <remarks>
/// <c>position</c> is the sequence at which a later stage is told: that of the document's first event, or of the event
/// that deleted it. Only created for a store that rebuilds a composite by identity.
/// </remarks>
internal class RebuildOutputTable: Table
{
    public const string Name = "mt_rebuild_output";

    public RebuildOutputTable(EventGraph eventGraph): base(new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        foreach (var index in eventGraph.IgnoredIndexes)
            IgnoredIndexes.Add(index);

        AddColumn("shard_name", "varchar").NotNull().AsPrimaryKey();
        AddColumn("tenant_id", "varchar").NotNull().AsPrimaryKey();
        AddColumn("identity", "varchar").NotNull().AsPrimaryKey();

        AddColumn("position", "bigint").NotNull();
        AddColumn("deleted", "boolean").NotNull();

        PrimaryKeyName = "pk_mt_rebuild_output";
    }
}
