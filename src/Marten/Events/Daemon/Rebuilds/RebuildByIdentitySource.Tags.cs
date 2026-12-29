#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using JasperFx.Events.Tags;
using Marten.Events.Archiving;
using Marten.Events.Daemon.Internals;
using Marten.Events.Dcb;
using Marten.Events.Schema;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Daemon.Rebuilds;

// marten#6518 / jasperfx#1570: the two reads of a rebuild by identity that differ when an identity is a DCB tag value,
// over the tag tables or the hstore column. The identity's text is TagValueCodec's in both, which is what the tag
// tables' values are rendered to and what the hstore column holds.
internal sealed partial class RebuildByIdentitySource
{
    private bool isHStore => _events.DcbStorageMode == DcbStorageMode.HStore;

    private IReadOnlyList<ITagTypeRegistration> tagTypesOf(RebuildByIdentityRequest request)
        => request.TagTypes
            .Select(x => _events.FindTagType(x) ?? throw new InvalidOperationException(
                $"Tag type '{x.FullNameInCode()}' is not registered. Call RegisterTagType<{x.Name}>() first."))
            .ToList();

    // Every value of the request's tag types that at least one event carries, among the events the projection reads at
    // or below the ceiling, with the sequence of the latest such event
    private void appendTagSeed(CommandBuilder builder, RebuildByIdentityRequest request)
    {
        var tagTypes = tagTypesOf(request);

        if (isHStore)
        {
            appendHStoreSeed(builder, request, tagTypes);
            return;
        }

        if (tagTypes.Count == 1)
        {
            appendTagTableSeed(builder, request, tagTypes[0]);
            return;
        }

        // The values of all the types together, each once
        builder.Append("select u.tenant_id, u.identity, max(u.latest) as latest from (");
        for (var i = 0; i < tagTypes.Count; i++)
        {
            if (i > 0) builder.Append(" union all ");
            appendTagTableSeed(builder, request, tagTypes[i]);
        }

        builder.Append(") as u group by u.tenant_id, u.identity");
    }

    private void appendTagTableSeed(CommandBuilder builder, RebuildByIdentityRequest request,
        ITagTypeRegistration tagType)
    {
        var schema = _events.DatabaseSchemaName;
        var text = EventTagTable.ValueAsText("t.value", tagType.SimpleType);

        builder.Append(
            $"select d.tenant_id, {text} as identity, max(d.seq_id) as latest from {EventTagTable.QualifiedNameFor(schema, tagType)} as t inner join {schema}.mt_events as d on d.seq_id = t.seq_id");

        // Under per-tenant partitioning a sequence is only unique within its tenant
        if (isConjoined) builder.Append(" and d.tenant_id = t.tenant_id");
        appendTagTablePruning(builder, request);

        appendSeededEvents(builder, request);

        // By the text for a date, whose first and last day can be stored in two ways (#6488)
        builder.Append(" group by d.tenant_id, ");
        builder.Append(tagType.SimpleType == typeof(DateOnly) ? text : "t.value");
    }

    // The tag tables are partitioned by is_archived along with mt_events
    private void appendTagTablePruning(CommandBuilder builder, RebuildByIdentityRequest request)
    {
        if (_events.UseArchivedStreamPartitioning && !request.IncludeArchivedEvents)
        {
            builder.Append($" and t.{IsArchivedColumn.ColumnName} = FALSE");
        }
    }

    private void appendHStoreSeed(CommandBuilder builder, RebuildByIdentityRequest request,
        IReadOnlyList<ITagTypeRegistration> tagTypes)
    {
        // One read of the events whatever the number of tag types: a row for each type's value on the event
        builder.Append(
            $"select d.tenant_id, v.value as identity, max(d.seq_id) as latest from {_events.DatabaseSchemaName}.mt_events as d cross join lateral (values ");
        for (var i = 0; i < tagTypes.Count; i++)
        {
            builder.Append(i > 0 ? ", (d.tags -> " : "(d.tags -> ");
            builder.AppendParameter(tagTypes[i].TableSuffix, NpgsqlDbType.Text);
            builder.Append(')');
        }

        builder.Append(") as v(value)");
        appendSeededEvents(builder, request);

        builder.Append(" and d.tags ?| ");
        builder.AppendParameter(tagTypes.Select(x => x.TableSuffix).ToArray(),
            NpgsqlDbType.Text | NpgsqlDbType.Array);
        builder.Append(" and v.value is not null group by d.tenant_id, v.value");
    }

    // The events that carry one of the page's values, with the daemon loader's filters, in one round trip. An event has
    // a row for each of its values on the page, with that value last.
    private void appendTagPage(CommandBuilder builder, string[] fields, RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page)
    {
        var tagTypes = tagTypesOf(plan.Request);
        var identities = page.Select(x => x.Identity).Distinct().ToArray();

        if (isHStore)
        {
            appendHStorePage(builder, fields, plan, tagTypes, identities);
        }
        else
        {
            appendTagTablePage(builder, fields, plan, tagTypes, identities);
        }

        builder.Append(" order by d.seq_id");
    }

    private void appendTagTablePage(CommandBuilder builder, string[] fields, RebuildByIdentityPlan plan,
        IReadOnlyList<ITagTypeRegistration> tagTypes, string[] identities)
    {
        var request = plan.Request;
        var schema = _events.DatabaseSchemaName;

        builder.Append($"select {fields.Select(x => "d." + x).Join(", ")}, s.type as stream_type, m.identity from (");

        for (var i = 0; i < tagTypes.Count; i++)
        {
            if (i > 0) builder.Append(" union all ");

            var tagType = tagTypes[i];
            builder.Append(
                $"select t.seq_id, {EventTagTable.ValueAsText("t.value", tagType.SimpleType)} as identity from {EventTagTable.QualifiedNameFor(schema, tagType)} as t where t.value = ANY(");

            // The text of the tickets, cast to the column's type, so the probe is a range of the primary key
            builder.AppendParameter(storedForms(tagType, identities), NpgsqlDbType.Text | NpgsqlDbType.Array);
            builder.Append($"::{EventTagTable.PostgresqlTypeFor(tagType.SimpleType)}[]) and t.seq_id <= ");
            builder.AppendParameter(plan.Ceiling, NpgsqlDbType.Bigint);

            if (isConjoined)
            {
                builder.Append(" and t.tenant_id = ");
                builder.AppendParameter(plan.TenantId, NpgsqlDbType.Varchar);
            }

            appendTagTablePruning(builder, request);
        }

        builder.Append($") as m inner join {schema}.mt_events as d on d.seq_id = m.seq_id");
        builder.Append($" inner join {schema}.mt_streams as s on d.stream_id = s.id");
        if (isConjoined) builder.Append(" and d.tenant_id = s.tenant_id");

        if (_events.UseArchivedStreamPartitioning && !request.IncludeArchivedEvents)
        {
            builder.Append($" and s.{IsArchivedColumn.ColumnName} = FALSE");
        }

        builder.Append(" where d.seq_id <= ");
        builder.AppendParameter(plan.Ceiling, NpgsqlDbType.Bigint);
        appendPlanTenant(builder, plan, "d");
        appendFilters(builder, filtersFor(request));
    }

    // A date tag from before #6488 may be stored as infinity for the last day there is, and -infinity for the first
    private static string[] storedForms(ITagTypeRegistration tagType, string[] identities)
    {
        if (tagType.SimpleType != typeof(DateOnly)) return identities;

        return identities
            .Concat(identities.Select(x => DcbTagValueSql.InfinityFor((DateOnly)TagValueCodec.Parse(x, typeof(DateOnly))))
                .OfType<string>())
            .ToArray();
    }

    // One probe of the GIN index for each value, and one of the streams' key for each event. PostgreSQL has no
    // statistics on what is in an hstore: it takes every value for one that a hundredth of the events carry, and left to
    // itself would read whole tables for a page. The offsets are what keeps it from joining in any other order. The
    // estimate stays as far off, past jit_above_cost, and PostgreSQL would compile every page for longer than it runs
    // (64 of 74 ms over a million events), so the page is read without: local to the transaction the two statements
    // share, which ends with them.
    private void appendHStorePage(CommandBuilder builder, string[] fields, RebuildByIdentityPlan plan,
        IReadOnlyList<ITagTypeRegistration> tagTypes, string[] identities)
    {
        var request = plan.Request;
        var schema = _events.DatabaseSchemaName;
        var columns = fields.Select(x => "d." + x).Join(", ");
        var filters = filtersFor(request);

        builder.Append("select set_config('jit', 'off', true); ");
        builder.Append($"select {columns}, s.type as stream_type, v.value as identity from unnest(");
        builder.AppendParameter(tagTypes.SelectMany(x => identities.Select(_ => x.TableSuffix)).ToArray(),
            NpgsqlDbType.Text | NpgsqlDbType.Array);
        builder.Append(", ");
        builder.AppendParameter(tagTypes.SelectMany(_ => identities).ToArray(),
            NpgsqlDbType.Text | NpgsqlDbType.Array);
        builder.Append(
            $") as v(key, value) cross join lateral (select {columns} from {schema}.mt_events as d where d.tags @> hstore(v.key, v.value) and d.seq_id <= ");
        builder.AppendParameter(plan.Ceiling, NpgsqlDbType.Bigint);
        appendPlanTenant(builder, plan, "d");
        appendFilters(builder, filters.Where(x => x is not AggregateTypeFilter));

        builder.Append(
            $" offset 0) as d cross join lateral (select s.type from {schema}.mt_streams as s where s.id = d.stream_id");
        appendPlanTenant(builder, plan, "s");
        if (_events.UseArchivedStreamPartitioning && !request.IncludeArchivedEvents)
        {
            builder.Append($" and s.{IsArchivedColumn.ColumnName} = FALSE");
        }

        appendFilters(builder, filters.OfType<AggregateTypeFilter>());
        builder.Append(" offset 0) as s");
    }

    // A page is one tenant's
    private void appendPlanTenant(CommandBuilder builder, RebuildByIdentityPlan plan, string alias)
    {
        if (!isConjoined) return;

        builder.Append($" and {alias}.tenant_id = ");
        builder.AppendParameter(plan.TenantId, NpgsqlDbType.Varchar);
    }
}
