using System;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

/// <summary>
/// #6420: which node builds how many shards of new projection versions on which database server, and the limits that were
/// set for the whole store. See <see cref="Marten.Storage.ProjectionBuildSlotStorage" />.
/// </summary>
/// <remarks>
/// Only the table in one database is used, the same one as for <see cref="ProjectionRolloutTable" />. The others have it
/// because every database of a store has the same schema. Not gated on any option, for the reason given on
/// <see cref="EventProgressionTable" /> (#5309).
/// </remarks>
internal class ProjectionBuildSlotTable: Table
{
    public const string Name = "mt_projection_build_slots";

    public ProjectionBuildSlotTable(EventGraph eventGraph): base(new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        foreach (var index in eventGraph.IgnoredIndexes)
            IgnoredIndexes.Add(index);

        // The claim of a node on a server. An empty server is the row with the limits, which never expires
        AddColumn<string>("server").AsPrimaryKey();
        AddColumn<Guid>("owner").AsPrimaryKey();
        AddColumn("running", "integer").NotNull();
        AddColumn("wanted", "integer").NotNull();
        AddColumn("granted", "integer").NotNull();
        AddColumn("expires", "timestamp with time zone");
        AddColumn("max_per_database", "integer");
        AddColumn("max_per_server", "integer");
    }
}
