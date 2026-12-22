#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using Marten.Internal.Storage;
using Marten.Linq.SqlGeneration;
using Marten.Schema;
using Marten.Storage.Metadata;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Internal.Operations;

/// <summary>
///     #6093: a commit-time check that a document is still at the expected Guid version or
///     numeric revision. The statement is a SELECT, so the row's version and last-modified
///     timestamp stay unchanged. The SELECT returns a row, so this is not a
///     <see cref="NoDataReturnedCall"/>.
/// </summary>
internal sealed class ExpectedVersionAssertion: IStorageOperation
{
    private readonly object _id;
    private readonly object _rawId;
    private readonly string _tableName;
    private readonly bool _softDelete;
    private readonly bool _conjoined;
    private readonly string _tenantId;
    private readonly Guid? _expectedVersion;
    private readonly long? _expectedRevision;

    public ExpectedVersionAssertion(
        IDocumentStorage storage,
        object id,
        object rawId,
        string tenantId,
        Guid? expectedVersion,
        long? expectedRevision)
    {
        DocumentType = storage.SourceType;
        _id = id;
        _rawId = rawId;
        _tableName = storage.TableName.QualifiedName;
        _softDelete = storage.DeleteFragment is SoftDelete;
        _conjoined = storage.TenancyStyle == TenancyStyle.Conjoined;
        _tenantId = tenantId;
        _expectedVersion = expectedVersion;
        _expectedRevision = expectedRevision;
    }

    public Type DocumentType { get; }

    public OperationRole Role() => OperationRole.Other;

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        builder.Append($"select d.id from {_tableName} as d where d.id = ");
        appendTypedParameter(builder, _rawId);

        builder.Append($" and d.{SchemaConstants.VersionColumn} = ");
        if (_expectedVersion.HasValue)
        {
            appendTypedParameter(builder, _expectedVersion.Value, NpgsqlDbType.Uuid);
        }
        else
        {
            appendTypedParameter(builder, _expectedRevision!.Value, NpgsqlDbType.Bigint);
        }

        if (_softDelete)
        {
            builder.Append($" and d.{SchemaConstants.DeletedColumn} = False");
        }

        if (_conjoined)
        {
            builder.Append($" and d.{TenantIdColumn.Name} = ");
            appendTypedParameter(builder, _tenantId, NpgsqlDbType.Varchar);
        }
    }

    public async Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
        {
            exceptions.Add(new ConcurrencyException(DocumentType, _id));
        }
    }

    private static void appendTypedParameter(ICommandBuilder builder, object value, NpgsqlDbType? dbType = null)
    {
        var parameter = builder.AppendParameter(value);
        if (parameter is NpgsqlParameter npgsql)
        {
            npgsql.NpgsqlDbType = dbType ?? PostgresqlProvider.Instance.ToParameterType(value.GetType());
        }
    }
}
