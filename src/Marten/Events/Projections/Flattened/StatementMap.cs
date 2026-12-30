#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Marten.Linq.Parsing;
using Marten.Util;
using Weasel.Postgresql.Tables;
using Weasel.Storage.Flattened;

namespace Marten.Events.Projections.Flattened;

public class StatementMap<T>: IEventHandler
{
    // #6521: the column mappings are Weasel's, shared with Polecat and Fisher. _ops holds the same mappings in the
    // terms the page writer and the SQL rebuild combine, one for one with _columnMaps.
    private readonly List<IColumnMap> _columnMaps = new();
    private readonly List<FlatTableColumnOp> _ops = new();
    private readonly FlatTableProjection _parent;
    private readonly MemberInfo[] _pkMembers;

    // Setters are realized in Compile() so they can read StoreOptions
    // (DuplicatedFieldEnumStorage and registered value types) off the EventGraph.
    private IParameterSetter<IEvent>[] _setters = Array.Empty<IParameterSetter<IEvent>>();
    private FlatTableStatement? _statement;
    private FlatTableEventKind _kind = FlatTableEventKind.Update;
    private readonly bool _streamIdentified;
    private readonly LambdaExpression? _computedKey;

    public StatementMap(FlatTableProjection parent, MemberInfo[] pkMembers)
    {
        _parent = parent;
        _pkMembers = pkMembers;

        _streamIdentified = pkMembers.IsEmpty();
    }

    internal StatementMap(FlatTableProjection parent, MemberInfo[] pkMembers, LambdaExpression? computedKey)
        : this(parent, pkMembers)
    {
        _computedKey = computedKey;
    }

    Type IEventHandler.EventType => typeof(T);

    FlatTableEventKind IEventHandler.Kind => _kind;

    IParameterSetter<IEvent> IEventHandler.KeySetter => _setters[0];

    MemberInfo[] IEventHandler.KeyMembers => _pkMembers;

    LambdaExpression? IEventHandler.ComputedKey => _computedKey;

    IReadOnlyList<FlatTableColumnOp> IEventHandler.Ops => _ops;

    internal bool HasMappings => _columnMaps.Count != 0;

    /// <summary>
    ///     The statement for one event of this type, for diagnostics and tests. Null until the projection is compiled.
    /// </summary>
    internal string? Sql => _statement?.Preview();

    public void Compile(EventGraph events, Table table)
    {
        var storeOptions = events.Options;
        var setters = new List<IParameterSetter<IEvent>>(_ops.Count + 1);

        // Primary-key setter is always at column index 0.
        if (_computedKey != null)
        {
            setters.Add(ComputedValue.BuildSetter<T>(_computedKey, storeOptions));
        }
        else if (_streamIdentified)
        {
            var setter = events.StreamIdentity == StreamIdentity.AsGuid
                ? (IParameterSetter<IEvent>)new ParameterSetter<IEvent, Guid>(e => e.StreamId)
                : new ParameterSetter<IEvent, string>(e => e.StreamKey!);
            setters.Add(setter);
        }
        else
        {
            setters.Add(FlatTableProjection.BuildPrimaryKeySetter<T>(_pkMembers, storeOptions));
        }

        // The mappings that read from the event take the parameters after the key, in the order they were declared.
        // That is the order Weasel's statement builder numbers them in.
        foreach (var op in _ops)
        {
            if (op.Computed == null && op.Members.Length == 0) continue;

            op.Setter = op.Computed != null
                ? ComputedValue.BuildSetter<T>(op.Computed, storeOptions)
                : FlatTableProjection.BuildSetterForMembers<T>(op.Members, storeOptions);
            setters.Add(op.Setter);
        }

        _setters = setters.ToArray();

        // A table without exactly one primary key column, or an event type without mappings, is refused when the
        // projection is validated. There is no statement to build for either.
        if (table.PrimaryKeyColumns.Count != 1 || _columnMaps.Count == 0)
        {
            _statement = null;
            return;
        }

        var upsert = FlatTableStatementBuilder.Upsert(PostgresqlFlatTableDialect.Instance, table, typeof(T),
            _columnMaps);

        _statement = FlatTableStatement.Parse(upsert.Sql);
        _kind = PostgresqlFlatTableDialect.IsPartialMapping(
            new FlatTableUpsertRequest(table, typeof(T), table.PrimaryKeyColumns[0], _columnMaps))
            ? FlatTableEventKind.Update
            : FlatTableEventKind.Upsert;
    }

    public void Handle(IDocumentOperations operations, IEvent e)
    {
        if (_statement == null)
        {
            throw new InvalidOperationException(
                $"The flat table mapping of {typeof(T).FullNameInCode()} onto {_parent.Table.Identifier} has not been compiled");
        }

        operations.QueueOperation(new SqlOperation(_statement, e, _setters));
    }

    // #6468: built from the simple name of the event type, so two event types with one simple name shared a
    // function. Nothing is written through the function since #6521. The name is kept so that the functions an
    // older version created can be found and dropped.
    private static string functionNameFor(Table table) =>
        $"mt_upsert_{table.Identifier.Name.ToLowerInvariant()}_{typeof(T).NameInCode().ToLowerInvariant().Sanitize()}";

    string? IEventHandler.UpsertFunctionName(Table table) => functionNameFor(table);

    private Table.ColumnExpression add<TColumn>(IColumnMap map, FlatTableColumnOp op)
    {
        _columnMaps.Add(map);
        _ops.Add(op);

        var table = _parent.Table;
        var column = table.ColumnFor(map.ColumnName);

        return column == null
            ? table.AddColumn<TColumn>(map.ColumnName)
            : new Table.ColumnExpression(table, column);
    }

    // Marten's own rule for the name, which is not Weasel's: each member in snake case as System.Text.Json writes
    // it, joined by an underscore. Changing it would move an existing projection's data to another column.
    private static string columnNameFor(MemberInfo[] members, string? columnName)
    {
        return columnName ?? members.Select(x => x.Name.ToSnakeCase()).Join("_");
    }

    /// <summary>
    ///     Map a single value in the event data to a column in the table
    /// </summary>
    /// <param name="members">A member of the event, or an expression over the event such as x => x.Miles * 2</param>
    /// <param name="columnName">Explicitly define the column name, otherwise this will be derived from the members</param>
    /// <typeparam name="TValue"></typeparam>
    /// <returns></returns>
    public Table.ColumnExpression Map<TValue>(Expression<Func<T, TValue>> members, string? columnName = null)
    {
        var path = MemberFinder.Determine(members);
        var name = columnNameFor(path, columnName);

        return add<TValue>(new MemberMap(name, typeof(TValue)),
            new FlatTableColumnOp(name, true) { Members = path, Computed = ComputedValue.From(members) });
    }


    /// <summary>
    ///     Directs the projection to increment the designated column by the value of the event data values
    /// </summary>
    /// <param name="members"></param>
    /// <param name="columnName"></param>
    /// <typeparam name="TValue"></typeparam>
    /// <returns></returns>
    public Table.ColumnExpression Increment<TValue>(Expression<Func<T, TValue>> members, string? columnName = null)
    {
        var path = MemberFinder.Determine(members);
        var name = columnNameFor(path, columnName);

        return add<TValue>(new IncrementMemberMap(name, typeof(TValue)),
            new FlatTableColumnOp(name, false) { Members = path, Computed = ComputedValue.From(members) });
    }

    /// <summary>
    ///     Directs the projection to increment by one the value of the designated column
    /// </summary>
    /// <param name="columnName"></param>
    /// <returns></returns>
    public Table.ColumnExpression Increment(string columnName)
    {
        // The creating event counts: after one event the column reads 1, not 0 (#5341)
        return add<int>(new IncrementMap(columnName),
            new FlatTableColumnOp(columnName, false) { Literal = "1", InsertLiteral = "1" });
    }

    /// <summary>
    ///     Directs the projection to decrement the designated column by the value of the event data values
    /// </summary>
    /// <param name="columnName"></param>
    /// <returns></returns>
    public Table.ColumnExpression Decrement<TValue>(Expression<Func<T, TValue>> members, string? columnName = null)
    {
        var path = MemberFinder.Determine(members);
        var name = columnNameFor(path, columnName);

        return add<TValue>(new DecrementMemberMap(name, typeof(TValue)),
            new FlatTableColumnOp(name, false) { Members = path, Computed = ComputedValue.From(members), Subtract = true });
    }

    /// <summary>
    ///     Directs the projection to decrement by one the value of the designated column
    /// </summary>
    /// <param name="columnName"></param>
    /// <returns></returns>
    public Table.ColumnExpression Decrement(string columnName)
    {
        return add<int>(new DecrementMap(columnName),
            new FlatTableColumnOp(columnName, false) { Literal = "1", Subtract = true, InsertLiteral = "0" });
    }

    /// <summary>
    ///     Set the designated column value to the explicit string value when this event type is encountered
    /// </summary>
    /// <param name="columnName"></param>
    /// <param name="value"></param>
    /// <returns></returns>
    public Table.ColumnExpression SetValue(string columnName, string value)
    {
        return add<string>(new SetStringValueMap(columnName, value),
            new FlatTableColumnOp(columnName, true) { Literal = FlatTableSql.Literal(value) });
    }

    /// <summary>
    ///     Set the designated column value to the explicit integer value when this event type is encountered
    /// </summary>
    /// <param name="columnName"></param>
    /// <param name="value"></param>
    /// <returns></returns>
    public Table.ColumnExpression SetValue(string columnName, int value)
    {
        return add<int>(new SetIntValueMap(columnName, value),
            new FlatTableColumnOp(columnName, true)
            {
                Literal = value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
    }
}
