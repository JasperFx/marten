using Marten.Events.Daemon.Switchover;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

/// <summary>
///     marten#6519: how many times a projection version was switched to another table in this database, forward and back.
///     One row per projection version, so it covers a shard or a tenant that has no progress yet.
/// </summary>
/// <remarks>
///     <para>
///         Only created for a store that turned the switchover on, like <see cref="ProjectionDefinitionsTable" />. It is a
///         table of its own and not a column of <see cref="EventProgressionTable" />, because a node on an older version
///         drops a column it doesn't know, and deletes and inserts the rows, which would set the value back to 0.
///     </para>
///     <para>The rows outlive the copies. <see cref="ProgressionGuard" /> reads them.</para>
/// </remarks>
internal class ProjectionGenerationsTable: Table
{
    public const string Name = "mt_projection_generations";

    public ProjectionGenerationsTable(EventGraph eventGraph): base(
        new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        AddColumn("projection_name", "varchar").NotNull().AsPrimaryKey();
        AddColumn("version", "integer").NotNull().AsPrimaryKey();
        AddColumn("generation", "bigint").NotNull().DefaultValueByExpression("0");

        // False once somebody removed the protection to go back to a Marten that knows nothing of it. The next switch sets it
        AddColumn("guarded", "boolean").NotNull().DefaultValueByExpression("true");
        PrimaryKeyName = "pk_mt_projection_generations";
    }
}

/// <summary>marten#6519: the record of each copy, as JasperFx wrote it, with the revision it is compared by.</summary>
internal class ProjectionCopiesTable: Table
{
    public const string Name = "mt_projection_copies";

    public ProjectionCopiesTable(EventGraph eventGraph): base(
        new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        AddColumn("projection_name", "varchar").NotNull().AsPrimaryKey();
        AddColumn("version", "integer").NotNull().AsPrimaryKey();
        AddColumn("revision", "bigint").NotNull();
        AddColumn("data", "jsonb").NotNull();

        // Marten's own part: the tables the copy was made with (SwitchoverGroup.TablesToJson)
        AddColumn("tables", "jsonb").NotNull();

        // Set by a switch, and taken back when every partition has followed its table (PartitionFollower)
        AddColumn("following", "boolean").NotNull().DefaultValueByExpression("false");
        PrimaryKeyName = "pk_mt_projection_copies";
    }
}

/// <summary>marten#6519: what the node that runs a shard last reported about it while there is a copy.</summary>
internal class ProjectionCopyShardsTable: Table
{
    public const string Name = "mt_projection_copy_shards";

    public ProjectionCopyShardsTable(EventGraph eventGraph): base(
        new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        AddColumn("projection_name", "varchar").NotNull().AsPrimaryKey();
        AddColumn("version", "integer").NotNull().AsPrimaryKey();
        AddColumn("shard", "varchar").NotNull().AsPrimaryKey();
        AddColumn("reported_at", "timestamp with time zone").NotNull();
        AddColumn("data", "jsonb").NotNull();
        PrimaryKeyName = "pk_mt_projection_copy_shards";
    }
}
