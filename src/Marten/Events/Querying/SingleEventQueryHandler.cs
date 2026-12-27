using System;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Internal;
using Marten.Internal.Storage;
using Marten.Linq.QueryHandlers;
using Marten.Linq.Selectors;
using Weasel.Postgresql;

namespace Marten.Events.Querying;

internal class SingleEventQueryHandler: IQueryHandler<IEvent>
{
    private readonly Guid _id;
    private readonly IEventStorage _selector;

    public SingleEventQueryHandler(Guid id, IEventStorage selector)
    {
        _id = id;
        _selector = selector;
    }

    public void ConfigureCommand(ICommandBuilder sql, IStorageSession session)
    {
        _selector.Apply(sql);

        sql.Append(" where id = ");
        sql.AppendParameter(_id);

        _selector.AddTenancyFilter(sql, session.TenantId);
    }

    public async Task<IEvent> HandleAsync(DbDataReader reader, IStorageSession session,
        CancellationToken token)
    {
        return await reader.ReadAsync(token).ConfigureAwait(false)
            ? await ((ISelector<IEvent>)_selector).ResolveAsync(reader, token).ConfigureAwait(false)
            : null;
    }

    public Task<int> StreamJson(Stream stream, DbDataReader reader, CancellationToken token)
    {
        throw new NotSupportedException();
    }
}
