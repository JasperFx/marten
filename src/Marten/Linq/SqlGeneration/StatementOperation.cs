#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Marten.Internal;
using Marten.Internal.Operations;
using Marten.Internal.Sessions;
using Marten.Internal.Storage;
using Marten.Linq.SqlGeneration.Filters;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.SqlGeneration;

/// <summary>
/// An UPDATE or DELETE built from a LINQ predicate. It never returns rows, so it is a
/// <see cref="NoDataReturnedCall" />, and that is load-bearing (#5743). Without the marker the batch called
/// <c>NextResult</c> after this statement, which produced no result set, and so skipped the NEXT operation's
/// result instead. A numeric-revision upsert queued after <c>UndoDeleteWhere</c> or <c>HardDeleteWhere</c> then
/// read nothing back and reported a ConcurrencyException for a write that had not conflicted. Its subclasses
/// (<see cref="Deletion" />, <c>PatchOperation</c>) always carried the marker; only the bare uses did not.
/// </summary>
internal class StatementOperation: Statement, IStorageOperation, NoDataReturnedCall
{
    private readonly IOperationFragment _operation;
    private readonly IDocumentStorage _storage;

    public StatementOperation(IDocumentStorage storage, IOperationFragment operation)
    {
        _storage = storage;
        _operation = operation;
        DocumentType = storage.SourceType;
    }

    public StatementOperation(IDocumentStorage storage, IOperationFragment operation, ISqlFragment where): this(storage,
        operation)
    {
        Wheres.Add(where);
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        Apply(builder);
    }

    public Type DocumentType { get; }

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    public OperationRole Role()
    {
        return _operation.Role();
    }

    protected override void configure(ICommandBuilder sql)
    {
        _operation.Apply(sql);
        writeWhereClause(sql);
    }

    protected void writeWhereClause(ICommandBuilder sql)
    {
        var appendNotDeleted = _operation is SoftDelete &&
                               !Wheres.Any(x => x.ContainsAny<ExcludeSoftDeletedFilter>());

        if (Wheres.Any())
        {
            sql.Append(" where ");
            Wheres[0].Apply(sql);
            for (var i = 1; i < Wheres.Count; i++)
            {
                sql.Append(" and ");
                Wheres[i].Apply(sql);
            }

            if (appendNotDeleted)
            {
                sql.Append(" and ");
                ExcludeSoftDeletedFilter.Instance.Apply(sql);
            }
        }
        else if (appendNotDeleted)
        {
            sql.Append(" where ");
            ExcludeSoftDeletedFilter.Instance.Apply(sql);
        }
    }

    public ISqlFragment ApplyFiltering<T>(DocumentSessionBase session, Expression<Func<T, bool>> expression)
    {
        Expression body = expression;
        if (expression is LambdaExpression l)
        {
            body = l.Body;
        }

        ParseWhereClause(new[] { body }, session, ((ILinqDocumentStorage)_storage).QueryMembers, _storage);

        return Wheres.SingleOrDefault();
    }
}
