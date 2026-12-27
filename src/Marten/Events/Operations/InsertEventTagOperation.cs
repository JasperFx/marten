#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten.Events.Dcb;
using Marten.Internal;
using Marten.Internal.Operations;
using Weasel.Postgresql;

using Marten.Services;
using Marten.Events.Schema;

namespace Marten.Events.Operations;

internal class InsertEventTagOperation: IStorageOperation, NoDataReturnedCall
{
    private readonly string _schemaName;
    private readonly ITagTypeRegistration _registration;
    private readonly long _seqId;
    private readonly object _value;
    private readonly bool _isConjoined;
    private readonly bool _useArchivedPartitioning;
    private readonly string? _tenantId;

    /// <param name="tenantId">
    /// #6486: the tenant of the stream the event belongs to. Null falls back to the tenant of the session that
    /// executes the operation, which is the parent's for an append made through <c>ForTenant</c>.
    /// </param>
    public InsertEventTagOperation(string schemaName, ITagTypeRegistration registration, long seqId, object tagValue,
        bool isConjoined = false, bool useArchivedPartitioning = false, string? tenantId = null)
    {
        _tenantId = tenantId;
        _schemaName = schemaName;
        _registration = registration;
        _seqId = seqId;
        _value = registration.ExtractValue(tagValue);
        _isConjoined = isConjoined;
        _useArchivedPartitioning = useArchivedPartitioning;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        var tenantId = _tenantId ?? session.TenantId;
        builder.Append("insert into ");
        builder.Append(EventTagTable.QualifiedNameFor(_schemaName, _registration));

        if (_isConjoined && _useArchivedPartitioning)
        {
            builder.Append(" (value, tenant_id, seq_id, is_archived) values (");
            DcbTagValueSql.AppendValue(builder, _value);
            builder.Append(", ");
            builder.AppendParameter(tenantId);
            builder.Append(", ");
            builder.AppendParameter(_seqId);
            builder.Append(", false");
        }
        else if (_isConjoined)
        {
            builder.Append(" (value, tenant_id, seq_id) values (");
            DcbTagValueSql.AppendValue(builder, _value);
            builder.Append(", ");
            builder.AppendParameter(tenantId);
            builder.Append(", ");
            builder.AppendParameter(_seqId);
        }
        else if (_useArchivedPartitioning)
        {
            builder.Append(" (value, seq_id, is_archived) values (");
            DcbTagValueSql.AppendValue(builder, _value);
            builder.Append(", ");
            builder.AppendParameter(_seqId);
            builder.Append(", false");
        }
        else
        {
            builder.Append(" (value, seq_id) values (");
            DcbTagValueSql.AppendValue(builder, _value);
            builder.Append(", ");
            builder.AppendParameter(_seqId);
        }

        builder.Append(") on conflict do nothing");
    }

    public Type DocumentType => typeof(IEvent);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    public OperationRole Role() => OperationRole.Events;
}
