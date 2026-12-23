#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten.Internal;
using Marten.Internal.Sessions;
using Marten.Linq.QueryHandlers;
using Weasel.Postgresql;

namespace Marten.Events.Dcb;

/// <summary>
///     #6310: the read-only <c>QueryByTagsAsync</c> inside a batch. The same events as the session's: the tag
///     predicate, the session's tenant under conjoined tenancy and no archived events, in sequence order, through the
///     where clause <see cref="DcbBoundaryEventsSql" /> writes for <c>FetchForWritingByTags</c>. Unlike that fetch, it
///     captures no tag versions, so the batch adds no boundary assertion to the session.
/// </summary>
internal class QueryByTagsHandler: IQueryHandler<IReadOnlyList<IEvent>>
{
    private readonly DocumentStore _store;
    private readonly EventTagQuery _query;

    public QueryByTagsHandler(DocumentStore store, EventTagQuery query)
    {
        if (query.Conditions.Count == 0)
        {
            throw new ArgumentException("EventTagQuery must have at least one condition.", nameof(query));
        }

        _store = store;
        _query = query;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        var storage = (EventDocumentStorage)((QuerySession)session).EventStorage();
        var selectFields = storage.SelectFields();

        builder.Append("select ");
        for (var f = 0; f < selectFields.Length; f++)
        {
            if (f > 0) builder.Append(", ");
            builder.Append("e.");
            builder.Append(selectFields[f]);
        }

        builder.Append(" from ");
        builder.Append(_store.Events.DatabaseSchemaName);
        builder.Append(".mt_events e");

        DcbBoundaryEventsSql.WriteWhere(builder, _store.Events, _query, session.TenantId, null);

        builder.Append(" order by e.seq_id");
    }

    public async Task<IReadOnlyList<IEvent>> HandleAsync(DbDataReader reader, IStorageSession session,
        CancellationToken token)
    {
        var storage = (EventDocumentStorage)((QuerySession)session).EventStorage();

        var events = new List<IEvent>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            events.Add(await storage.ResolveAsync(reader, token).ConfigureAwait(false));
        }

        return events;
    }

    public Task<int> StreamJson(Stream stream, DbDataReader reader, CancellationToken token)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
///     #6310: the read-only <c>AggregateByTagsAsync</c> inside a batch: the events of
///     <see cref="QueryByTagsHandler" /> folded by the aggregator for <typeparamref name="T" />, or null when no event
///     matches, as the session's.
/// </summary>
internal class AggregateByTagsHandler<T>: IQueryHandler<T?> where T : class
{
    private readonly DocumentStore _store;
    private readonly QueryByTagsHandler _events;

    public AggregateByTagsHandler(DocumentStore store, EventTagQuery query)
    {
        _store = store;
        _events = new QueryByTagsHandler(store, query);
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        _events.ConfigureCommand(builder, session);
    }

    public async Task<T?> HandleAsync(DbDataReader reader, IStorageSession session, CancellationToken token)
    {
        var events = await _events.HandleAsync(reader, session, token).ConfigureAwait(false);
        if (events.Count == 0) return default;

        var aggregator = _store.Options.Projections.AggregatorFor<T>(((QuerySession)session).Providers)
                         ?? throw new InvalidOperationException(
                             $"Cannot find an aggregator for type '{typeof(T).Name}'. " +
                             "Ensure the type has Apply methods or a registered projection.");

        return await aggregator.BuildAsync(events, (QuerySession)session, default, token).ConfigureAwait(false);
    }

    public Task<int> StreamJson(Stream stream, DbDataReader reader, CancellationToken token)
    {
        throw new NotSupportedException();
    }
}
