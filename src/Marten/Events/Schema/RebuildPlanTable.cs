using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

/// <summary>
/// marten#6212 / jasperfx#1321: the plan of a rebuild by identity, one row per shard and tenant being rebuilt: the
/// ceiling captured once when the rebuild is seeded, and its progress in identities.
/// </summary>
/// <remarks>
/// <para>
/// Written by <c>RebuildByIdentitySource</c> (marten#6518). It shipped in Marten 10.0 so the schema change landed
/// with the major, and it stays empty on a store that never rebuilds by identity.
/// </para>
/// <para>
/// The same shape as Polecat's (polecat#1167) and Fisher's (fisher#708). <c>shard_name</c> is the shard's identity,
/// its tenant included. <c>tenant_id</c> is part of the primary key, so a store-global plan is stored under the
/// empty string, as in <see cref="EventRangeMarkTable" />. That is one plan for all tenants under conjoined
/// tenancy, whose queue rows carry each identity's tenant; one plan per tenant under per-tenant partitioning, where
/// each tenant has its own shard; and one per database under database-per-tenant. Not gated on any option, for the
/// reason given on <see cref="EventProgressionTable" /> (#5309).
/// </para>
/// </remarks>
internal class RebuildPlanTable: Table
{
    public const string Name = "mt_rebuild_plan";

    /// <summary>The <c>tenant_id</c> of a store-global rebuild.</summary>
    public const string GlobalTenant = "";

    public RebuildPlanTable(EventGraph eventGraph): base(new PostgresqlObjectName(eventGraph.DatabaseSchemaName, Name))
    {
        foreach (var index in eventGraph.IgnoredIndexes)
            IgnoredIndexes.Add(index);

        AddColumn("shard_name", "varchar").NotNull().AsPrimaryKey();
        AddColumn("tenant_id", "varchar").NotNull().AsPrimaryKey();

        // The sequence the rebuild folds every identity up to, captured once and kept across a resume
        AddColumn("ceiling", "bigint").NotNull();

        // Progress in identities: how many were queued, how many are done, how many failed
        AddColumn("total", "bigint").NotNull().DefaultValueByExpression("0");
        AddColumn("completed", "bigint").NotNull().DefaultValueByExpression("0");
        AddColumn("failed", "bigint").NotNull().DefaultValueByExpression("0");

        AddColumn("status", "varchar(20)").NotNull();
        AddColumn("started_at", "timestamp with time zone").NotNull()
            .DefaultValueByExpression("(transaction_timestamp())");
        AddColumn("last_page_at", "timestamp with time zone").AllowNulls();

        PrimaryKeyName = "pk_mt_rebuild_plan";
    }
}
