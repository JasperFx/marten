#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Tags;
using Marten.Internal;
using Marten.Internal.Sessions;
using Marten.Linq.QueryHandlers;
using Marten.Storage;
using Weasel.Postgresql;

namespace Marten.Events.Dcb;

internal class EventsExistByTagsHandler: IQueryHandler<bool>
{
    private readonly DocumentStore _store;
    private readonly EventTagQuery _query;

    public EventsExistByTagsHandler(DocumentStore store, EventTagQuery query)
    {
        _store = store;
        _query = query;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        var conditions = _query.Conditions;
        if (conditions.Count == 0)
        {
            throw new ArgumentException("EventTagQuery must have at least one condition.");
        }

        var schema = _store.Events.DatabaseSchemaName;

        if (_store.Events.DcbStorageMode == DcbStorageMode.HStore)
        {
            builder.Append("select exists (select 1 from ");
            builder.Append(schema);
            builder.Append(".mt_events e where ");
            HStoreDcbQueryFragment.AppendOrPredicate(builder, _store.Events, conditions, "e");

            if (_store.Events.TenancyStyle == TenancyStyle.Conjoined)
            {
                builder.Append(" and e.tenant_id = ");
                builder.AppendParameter(session.TenantId);
            }

            // #5677: archived events are excluded, as in every other event query
            builder.Append(" and e.is_archived = false");
            DcbBoundaryEventsSql.WriteNotSkipped(builder, _store.Events);

            builder.Append(" limit 1)");
            return;
        }

        var distinctTagTypes = conditions.Select(c => c.TagType).Distinct().ToList();

        builder.Append("select exists (select 1 from ");

        var first = true;
        for (var i = 0; i < distinctTagTypes.Count; i++)
        {
            var tagType = distinctTagTypes[i];
            var registration = _store.Events.FindTagType(tagType)
                               ?? throw new InvalidOperationException(
                                   $"Tag type '{tagType.Name}' is not registered. Call RegisterTagType<{tagType.Name}>() first.");

            var alias = $"t{i}";
            if (first)
            {
                builder.Append(schema);
                builder.Append(".mt_event_tag_");
                builder.Append(registration.TableSuffix);
                builder.Append(" ");
                builder.Append(alias);
                first = false;
            }
            else
            {
                builder.Append(" inner join ");
                builder.Append(schema);
                builder.Append(".mt_event_tag_");
                builder.Append(registration.TableSuffix);
                builder.Append(" ");
                builder.Append(alias);
                builder.Append(" on t0.seq_id = ");
                builder.Append(alias);
                builder.Append(".seq_id");
            }
        }

        // #5677: always join mt_events -- the tag tables only carry is_archived under archived-stream
        // partitioning, and the archived restriction has to hold either way. Under conjoined tenancy
        // seq_id is not unique across tenants, so the join matches tenant_id too.
        builder.Append(" inner join ");
        builder.Append(schema);
        builder.Append(".mt_events e on t0.seq_id = e.seq_id");
        if (_store.Events.TenancyStyle == TenancyStyle.Conjoined)
        {
            builder.Append(" and t0.tenant_id = e.tenant_id");
        }

        builder.Append(" where (");
        for (var i = 0; i < conditions.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(" or ");
            }

            var condition = conditions[i];
            var tagIndex = distinctTagTypes.IndexOf(condition.TagType);
            var alias = $"t{tagIndex}";

            builder.Append("(");

            // #6488: a DateOnly is bound as the day, and its min/max also match the infinity a rich append stored
            var registration = _store.Events.FindTagType(condition.TagType)!;
            var value = registration.ExtractValue(condition.TagValue)!;
            DcbTagValueSql.AppendEquals(builder, alias + ".value", value);

            if (condition.EventType != null)
            {
                builder.Append(" and e.type = ");
                var eventTypeName = _store.Events.EventMappingFor(condition.EventType).EventTypeName;
                builder.AppendParameter(eventTypeName);
            }

            builder.Append(")");
        }

        builder.Append(")");

        // Filter by tenant_id for conjoined tenancy
        if (_store.Events.TenancyStyle == TenancyStyle.Conjoined)
        {
            builder.Append(" and t0.tenant_id = ");
            builder.AppendParameter(session.TenantId);
        }

        builder.Append(" and e.is_archived = false");
        DcbBoundaryEventsSql.WriteNotSkipped(builder, _store.Events);

        builder.Append(" limit 1)");
    }

    public async Task<bool> HandleAsync(DbDataReader reader, IStorageSession session, CancellationToken token)
    {
        return await reader.ReadAsync(token).ConfigureAwait(false) &&
               await reader.GetFieldValueAsync<bool>(0, token).ConfigureAwait(false);
    }

    public Task<int> StreamJson(Stream stream, DbDataReader reader, CancellationToken token)
    {
        throw new NotSupportedException();
    }
}
