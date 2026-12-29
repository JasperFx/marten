using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

/// <summary>
/// marten#6006: what each projection's definition was when its documents were last fully built, and what it is
/// now. One row per projection name and version in each database, and not per shard or per tenant: every tenant of
/// a database runs the same build. Written when a shard starts and when a session first runs an inline projection.
/// </summary>
/// <remarks>
/// <para>
/// <b>Only created for a store that tracks definitions</b>
/// (<see cref="Marten.Events.Projections.ProjectionOptions.TrackDefinitions" />), unlike the tables around it
/// that are always created (#5309). A store that never asks for tracking gets no table. A store that stops asking
/// leaves the table where it is: a migration never drops a table it does not know.
/// </para>
/// <para>
/// Rebuild teardown leaves the row alone. A finished rebuild is what makes the current definition the clean one,
/// so the row has to be there when the rebuild ends.
/// </para>
/// </remarks>
internal class ProjectionDefinitionsTable: Table
{
    public const string Name = "mt_projection_definitions";

    public ProjectionDefinitionsTable(EventGraph eventGraph): base(
        new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        foreach (var index in eventGraph.IgnoredIndexes)
            IgnoredIndexes.Add(index);

        AddColumn("name", "varchar").NotNull().AsPrimaryKey();
        AddColumn("version", "integer").NotNull().AsPrimaryKey();

        // The hashing scheme of the current definition's code, 0 when it has none. In the JSON too; here to filter on
        AddColumn("scheme", "integer").NotNull().DefaultValueByExpression("0");

        // The definition the stored documents were last fully built under
        AddColumn("clean", "jsonb").NotNull();

        // The definition that ran last. Differs from clean while the documents are a mix of two definitions
        AddColumn("current", "jsonb").NotNull();

        // The definitions that were current before, oldest first, as a JSON array
        AddColumn("history", "jsonb").NotNull();

        // The assembly that holds the projection and its informational version, as the node that wrote current saw
        // it. For display only
        AddColumn("registered_by", "varchar").AllowNulls();

        // Raised by every write, so that two nodes starting at once cannot overwrite each other
        AddColumn("revision", "integer").NotNull().DefaultValueByExpression("1");

        AddColumn("created_at", "timestamp with time zone").NotNull()
            .DefaultValueByExpression("(transaction_timestamp())");
        AddColumn("changed_at", "timestamp with time zone").NotNull()
            .DefaultValueByExpression("(transaction_timestamp())");
        AddColumn("clean_at", "timestamp with time zone").NotNull()
            .DefaultValueByExpression("(transaction_timestamp())");

        PrimaryKeyName = "pk_mt_projection_definitions";
    }
}
