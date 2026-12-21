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
///     #6285: a delete that succeeds only when <c>mt_version</c> still matches the expected Guid
///     version or numeric revision. The statement returns <c>id</c>, so this operation is not a
///     <see cref="NoDataReturnedCall"/> and not an <see cref="IDeletion"/> — <see cref="IDeletion"/>
///     is itself a no-data call, and marking a RETURNING statement that way would desynchronize
///     the batched reader (#5210 / #5743).
/// </summary>
internal sealed class ExpectedVersionDeletion: IStorageOperation, IExpectedVersionDeletion
{
    private readonly object _rawId;
    private readonly string _tableName;
    private readonly bool _softDelete;
    private readonly bool _conjoined;
    private readonly string _tenantId;
    private readonly Guid? _expectedVersion;
    private readonly long? _expectedRevision;

    public ExpectedVersionDeletion(
        IDocumentStorage storage,
        object id,
        object rawId,
        string tenantId,
        object? document,
        Guid? expectedVersion,
        long? expectedRevision)
    {
        DocumentType = storage.SourceType;
        Id = id;
        Document = document!;
        _rawId = rawId;
        _tableName = storage.TableName.QualifiedName;
        _softDelete = storage.DeleteFragment is SoftDelete;
        _conjoined = storage.TenancyStyle == TenancyStyle.Conjoined;
        _tenantId = tenantId;
        _expectedVersion = expectedVersion;
        _expectedRevision = expectedRevision;
    }

    public Type DocumentType { get; }

    public object Document { get; set; }

    public object Id { get; set; }

    public OperationRole Role() => OperationRole.Deletion;

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        if (_softDelete)
        {
            builder.Append(
                $"update {_tableName} as d set {SchemaConstants.DeletedColumn} = True, {SchemaConstants.DeletedAtColumn} = now()");
        }
        else
        {
            builder.Append($"delete from {_tableName} as d");
        }

        builder.Append(" where d.id = ");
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

        builder.Append(" returning d.id");
    }

    public async Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
        {
            exceptions.Add(new ConcurrencyException(DocumentType, Id));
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

/// <summary>
///     A version-checked delete queued on the unit of work. Kept separate from
///     <see cref="IDeletion"/> so the operation can return its <c>RETURNING</c> row.
/// </summary>
internal interface IExpectedVersionDeletion
{
    Type DocumentType { get; }
    object Document { get; }
    object Id { get; }
}

/// <summary>
///     Presents a version-checked delete as an <see cref="IDeletion"/> on <c>IChangeSet.Deleted</c>
///     without putting the live operation on the no-data path.
/// </summary>
internal sealed class ExpectedVersionDeletionAdapter: IDeletion
{
    public ExpectedVersionDeletionAdapter(IExpectedVersionDeletion deletion)
    {
        DocumentType = deletion.DocumentType;
        Document = deletion.Document;
        Id = deletion.Id;
    }

    public Type DocumentType { get; }
    public object Document { get; set; }
    public object Id { get; set; }

    public OperationRole Role() => OperationRole.Deletion;

    public void ConfigureCommand(Weasel.Core.ICommandBuilder builder, IStorageSession session)
    {
    }

    public Task PostprocessAsync(System.Data.Common.DbDataReader reader, IList<Exception> exceptions,
        CancellationToken token)
        => Task.CompletedTask;
}
