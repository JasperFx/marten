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

        // #6487: the same where clause as FetchForWritingByTags and the #6035 recount, so "do any events match"
        // asks about exactly the events a tag read returns. The tag table branch used to inner join the table of
        // every tag type the query named and apply the conditions with `or` above the joins, so an event without a
        // row in one of those tables was gone before the `or`: a query over two tag types found only the events
        // carrying both. Each condition is now its own probe, combined on seq_id (#5897).
        builder.Append("select exists (select 1 from ");
        builder.Append(_store.Events.DatabaseSchemaName);
        builder.Append(".mt_events e");
        DcbBoundaryEventsSql.WriteWhere(builder, _store.Events, _query, session.TenantId, null);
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
