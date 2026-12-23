using System.Collections.Generic;
using Marten.Storage;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

/// <summary>
/// #6420: how far each projection version is in its rollout. Read and written by
/// <c>store.Advanced.ProjectionRollouts</c>, through <see cref="ProjectionRolloutStorage" />.
/// </summary>
/// <remarks>
/// <para>
/// The state is one decision for the whole store, so only one database's table is used, see
/// <see cref="ProjectionRolloutStorage.FindHomeAsync" />. The others have the table because every database of a store
/// has the same schema, and it stays empty there.
/// </para>
/// <para>
/// A table of its own rather than a column on <see cref="EventProgressionTable" />, because a held version has no
/// progression row, a version can have thousands of them (one per tenant), and a rebuild deletes them. Like
/// <see cref="ProjectionFloorTable" />, nothing that resets event data deletes from it.
/// </para>
/// <para>
/// Not gated on any option, for the reason given on <see cref="EventProgressionTable" /> (#5309). It matters more
/// than usual here: the release that registers a waiting version runs next to one that does not.
/// </para>
/// </remarks>
internal class ProjectionRolloutTable: Table
{
    public const string Name = "mt_event_projection_rollouts";

    public ProjectionRolloutTable(EventGraph eventGraph): base(new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        foreach (var index in eventGraph.IgnoredIndexes)
            IgnoredIndexes.Add(index);

        AddColumn<string>("name").AsPrimaryKey();
        AddColumn("version", "bigint").AsPrimaryKey();
        // Whose record this is: '' for the state of the version, or one database or one running application
        AddColumn<string>("scope").AsPrimaryKey();
        // The name of the ProjectionRolloutState, so an older node can still read what a newer one wrote
        AddColumn<string>("state").NotNull();
        AddColumn("prior_version", "bigint");
        AddColumn("behind", "bigint");
        AddColumn<string>("detail");
        AddColumn("state_since", "timestamp with time zone").NotNull();
        AddColumn("last_updated", "timestamp with time zone").NotNull();
    }
}

/// <summary>
/// #6420: the <see cref="ProjectionRolloutTable" /> on its own, for the maintenance database of a store that creates its
/// databases on one server. Nothing else of Marten is in that database.
/// </summary>
internal class ProjectionRolloutSchema: FeatureSchemaBase
{
    private readonly StoreOptions _options;

    public ProjectionRolloutSchema(StoreOptions options): base("ProjectionRollouts", options.Advanced.Migrator)
    {
        _options = options;
    }

    protected override IEnumerable<ISchemaObject> schemaObjects()
    {
        yield return new ProjectionRolloutTable(_options.EventGraph);
        yield return new ProjectionBuildSlotTable(_options.EventGraph);
    }
}
