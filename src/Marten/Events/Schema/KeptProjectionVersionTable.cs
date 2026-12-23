using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

/// <summary>
///     marten#6420: which prior version is served while a version of a projection is built, and when that version caught
///     up in this database. One row per version that kept a prior version.
/// </summary>
/// <remarks>
///     Only part of the schema while a projection keeps its prior version. The row has to outlive that: it is how the
///     next release finds out that it dropped the prior version too early.
/// </remarks>
internal class KeptProjectionVersionTable: Table
{
    public const string Name = "mt_kept_projection_versions";

    public KeptProjectionVersionTable(EventGraph eventGraph): base(
        new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        AddColumn("projection_name", "varchar").NotNull().AsPrimaryKey();
        AddColumn("version", "bigint").NotNull().AsPrimaryKey();
        AddColumn("prior_version", "bigint").NotNull();
        AddColumn("caught_up_at", "timestamp with time zone").AllowNulls();

        PrimaryKeyName = "pk_mt_kept_projection_versions";
    }
}
