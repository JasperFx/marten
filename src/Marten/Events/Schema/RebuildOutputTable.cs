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
/// that deleted it. <c>deleted_before</c> is the last deletion of a document that exists again, and
/// <see cref="NeverDeleted" /> for any other. Only created for a store that rebuilds a composite by identity.
/// </remarks>
internal class RebuildOutputTable: Table
{
    public const string Name = "mt_rebuild_output";

    /// <summary>In <c>deleted_before</c>, for a document that is not one that was deleted and created again.</summary>
    public const long NeverDeleted = 0;

    /// <summary>
    /// In <c>deleted_before</c>, what a row from before that column has: whether the document was deleted before isn't
    /// known, so nothing may be made of the row.
    /// </summary>
    public const long Unknown = -1;

    public RebuildOutputTable(EventGraph eventGraph): base(new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        foreach (var index in eventGraph.IgnoredIndexes)
            IgnoredIndexes.Add(index);

        AddColumn("shard_name", "varchar").NotNull().AsPrimaryKey();
        AddColumn("tenant_id", "varchar").NotNull().AsPrimaryKey();
        AddColumn("identity", "varchar").NotNull().AsPrimaryKey();

        AddColumn("position", "bigint").NotNull();
        AddColumn("deleted", "boolean").NotNull();
        AddColumn("deleted_before", "bigint").NotNull().DefaultValue(Unknown);

        PrimaryKeyName = "pk_mt_rebuild_output";
    }
}
