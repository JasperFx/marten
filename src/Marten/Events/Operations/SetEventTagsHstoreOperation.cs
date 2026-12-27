#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Internal;
using Marten.Internal.Operations;
using NpgsqlTypes;
using Weasel.Postgresql;

using Marten.Services;

namespace Marten.Events.Operations;

/// <summary>
/// Writes DCB tags inline on <c>mt_events.tags</c> for an event whose <c>seq_id</c>
/// is already known (rich append mode). Merges with any existing tags via the
/// <c>hstore || hstore</c> concatenation operator so multiple tag writes on the same
/// event compose correctly.
/// </summary>
internal class SetEventTagsHstoreOperation: IStorageOperation, NoDataReturnedCall
{
    private readonly string _schemaName;
    private readonly long _seqId;
    private readonly Dictionary<string, string> _tags;
    private readonly bool _isConjoined;
    private readonly string? _tenantId;

    /// <param name="tenantId">
    /// #6486: the tenant of the stream the event belongs to. Null falls back to the tenant of the session that
    /// executes the operation, which is the parent's for an append made through <c>ForTenant</c>.
    /// </param>
    public SetEventTagsHstoreOperation(string schemaName, long seqId, Dictionary<string, string> tags,
        bool isConjoined, string? tenantId = null)
    {
        _tenantId = tenantId;
        _schemaName = schemaName;
        _seqId = seqId;
        _tags = tags;
        _isConjoined = isConjoined;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        builder.Append("update ");
        builder.Append(_schemaName);
        builder.Append(".mt_events set tags = coalesce(tags, ''::hstore) || ");
        var p = builder.AppendParameter(_tags);
        p.NpgsqlDbType = NpgsqlDbType.Hstore;
        builder.Append(" where seq_id = ");
        builder.AppendParameter(_seqId);
        if (_isConjoined)
        {
            builder.Append(" and tenant_id = ");
            builder.AppendParameter(_tenantId ?? session.TenantId);
        }
    }

    public Type DocumentType => typeof(IEvent);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    public OperationRole Role() => OperationRole.Events;
}
