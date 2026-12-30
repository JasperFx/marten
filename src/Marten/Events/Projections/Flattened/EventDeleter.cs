#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using JasperFx.Events;
using Weasel.Postgresql.Tables;
using Weasel.Storage.Flattened;

namespace Marten.Events.Projections.Flattened;

internal class EventDeleter<T>: IEventHandler
{
    private FlatTableStatement? _statement;
    private IParameterSetter<IEvent>? _parameter;
    private readonly MemberInfo[] _pkMembers;

    public EventDeleter(MemberInfo[] members, Table table, LambdaExpression? computedKey = null)
    {
        ComputedKey = computedKey;
        _pkMembers = members;
    }

    public void Compile(EventGraph events, Table table)
    {
        if (ComputedKey != null)
        {
            _parameter = ComputedValue.BuildSetter<T>(ComputedKey, events.Options);
        }
        else if (_pkMembers.Length != 0)
        {
            _parameter = FlatTableProjection.BuildPrimaryKeySetter<T>(_pkMembers, events.Options);
        }
        else
        {
            _parameter = events.StreamIdentity == StreamIdentity.AsGuid
                ? (IParameterSetter<IEvent>)new ParameterSetter<IEvent, Guid>(e => e.StreamId)
                : new ParameterSetter<IEvent, string>(e => e.StreamKey!);
        }

        // A table without exactly one primary key column is refused when the projection is validated
        _statement = table.PrimaryKeyColumns.Count == 1
            ? FlatTableStatement.Parse(FlatTableStatementBuilder.Delete(PostgresqlFlatTableDialect.Instance, table))
            : null;
    }

    public Type EventType => typeof(T);

    public FlatTableEventKind Kind => FlatTableEventKind.Delete;

    public IParameterSetter<IEvent> KeySetter => _parameter!;

    public MemberInfo[] KeyMembers => _pkMembers;

    public LambdaExpression? ComputedKey { get; }

    public IReadOnlyList<FlatTableColumnOp> Ops => [];

    internal string? Sql => _statement?.Preview();

    public void Handle(IDocumentOperations operations, IEvent e)
    {
        if (_statement == null)
        {
            throw new InvalidOperationException(
                $"The flat table deletion for {typeof(T).FullName} has not been compiled");
        }

        operations.QueueOperation(new SqlOperation(_statement, e, [_parameter!]));
    }

    public string? UpsertFunctionName(Table table) => null;
}
