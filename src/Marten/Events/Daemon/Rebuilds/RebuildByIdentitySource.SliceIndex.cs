#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Archiving;
using Marten.Events.Schema;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Daemon.Rebuilds;

// jasperfx#1571: the two reads of a rebuild by identity where the projection's slice index says which identities there
// are and which events each of them got. The tenant is the row's: a projection across tenants keeps its documents in the
// default tenant, whatever tenants their events are in.
internal sealed partial class RebuildByIdentitySource
{
    private static bool isBySliceIndex(RebuildByIdentityRequest request)
        => request.IdentityAccess.Class == IdentityAccessClass.SliceIndex;

    private string sliceIndexTableOf(RebuildByIdentityRequest request)
        => $"{_events.DatabaseSchemaName}.{SliceIndexTable.NameFor(request.SliceIndexOf.Name, request.SliceIndexOf.Version)}";

    // Under per-tenant partitioning a sequence is only unique within its tenant
    private void appendSliceIndexJoin(CommandBuilder builder)
    {
        builder.Append($" inner join {_events.DatabaseSchemaName}.mt_events as d on d.seq_id = i.seq_id");
        if (_events.UseTenantPartitionedEvents) builder.Append(" and d.tenant_id = i.tenant_id");
    }

    // Every identity the index has a row for, among the events the projection reads at or below the ceiling, with the
    // sequence of the latest such event
    private void appendSliceIndexSeed(CommandBuilder builder, RebuildByIdentityRequest request)
    {
        var text = EventTagTable.ValueAsText("i.identity", SliceIndexTable.SimpleTypeOf(request.IdentityType));

        builder.Append(
            $"select i.tenant_id, {text} as identity, max(i.seq_id) as latest from {sliceIndexTableOf(request)} as i");
        appendSliceIndexJoin(builder);
        appendSeededEvents(builder, request);
        builder.Append(" group by i.tenant_id, i.identity");
    }

    // The events the index lists for the page's identities, with the daemon loader's filters, in one round trip. An event
    // has a row for each of its identities on the page, with that identity last.
    private void appendSliceIndexPage(CommandBuilder builder, string[] fields, RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page)
    {
        var request = plan.Request;
        var schema = _events.DatabaseSchemaName;
        var simpleType = SliceIndexTable.SimpleTypeOf(request.IdentityType);

        builder.Append(
            $"select {fields.Select(x => "d." + x).Join(", ")}, s.type as stream_type, {EventTagTable.ValueAsText("i.identity", simpleType)} as identity from {sliceIndexTableOf(request)} as i");
        appendSliceIndexJoin(builder);

        builder.Append($" inner join {schema}.mt_streams as s on d.stream_id = s.id");
        if (isConjoined) builder.Append(" and d.tenant_id = s.tenant_id");

        if (_events.UseArchivedStreamPartitioning && !request.IncludeArchivedEvents)
        {
            builder.Append($" and s.{IsArchivedColumn.ColumnName} = FALSE");
        }

        // The text of the tickets, cast to the column's type, so the probe is a range of the primary key
        builder.Append(" where i.tenant_id = ");
        builder.AppendParameter(plan.TenantId, NpgsqlDbType.Varchar);
        builder.Append(" and i.identity = ANY(");
        builder.AppendParameter(storedForms(simpleType, page.Select(x => x.Identity).Distinct().ToArray()),
            NpgsqlDbType.Text | NpgsqlDbType.Array);
        builder.Append($"::{SliceIndexTable.PostgresqlTypeFor(simpleType)}[]) and i.seq_id <= ");
        builder.AppendParameter(plan.Ceiling, NpgsqlDbType.Bigint);

        appendFilters(builder, filtersFor(request));
        builder.Append(" order by d.seq_id");
    }
}
