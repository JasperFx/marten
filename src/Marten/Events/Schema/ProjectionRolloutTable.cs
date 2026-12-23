using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

/// <summary>
/// #6420: the rollout state of each projection version that was registered with
/// <c>AsyncOptions.StartWhenReleased()</c> and has been released. Read and written by
/// <c>store.Advanced.ProjectionRollouts</c>.
/// </summary>
/// <remarks>
/// <para>
/// Every database of a multi-database store has this table and its own copy of a release. A database's daemon then
/// depends on no other database, and the state is in the same database, and so in reach of the same transaction, as
/// the progression rows it is about.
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
        // The name of the ProjectionRolloutState, so an older node can still read what a newer one wrote
        AddColumn<string>("state").NotNull();
        AddColumn("last_updated", "timestamp with time zone")
            .DefaultValueByExpression("(transaction_timestamp())");
    }
}
