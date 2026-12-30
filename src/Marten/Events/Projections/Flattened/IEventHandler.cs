#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using JasperFx.Events;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Projections.Flattened;

internal enum FlatTableEventKind
{
    /// <summary>
    ///     The event type maps every column other than the primary key, so it creates the row or updates it
    /// </summary>
    Upsert,

    /// <summary>
    ///     The event type maps only some columns, so it only updates a row that exists (#4255)
    /// </summary>
    Update,

    /// <summary>
    ///     The event type deletes the row
    /// </summary>
    Delete
}

/// <summary>
///     What one mapping of an event type does to its column, in the terms the page writer and the SQL rebuild
///     combine (#6521): the column is either set to a value or has a value added to it.
/// </summary>
internal sealed class FlatTableColumnOp
{
    public FlatTableColumnOp(string columnName, bool isSet)
    {
        ColumnName = columnName;
        IsSet = isSet;
    }

    public string ColumnName { get; }

    /// <summary>
    ///     True for <c>Map()</c> and <c>SetValue()</c>. False for <c>Increment()</c> and <c>Decrement()</c>.
    /// </summary>
    public bool IsSet { get; }

    /// <summary>
    ///     The members that lead from the event to the value. Empty when the value does not come from the event.
    /// </summary>
    public MemberInfo[] Members { get; init; } = [];

    /// <summary>
    ///     The mapping itself when it is more than a member of the event, as <c>x => x.Miles * 2</c> is
    /// </summary>
    public LambdaExpression? Computed { get; init; }

    /// <summary>
    ///     Reads the value from the event. Null when the value does not come from the event. Built when the
    ///     projection is compiled, because it depends on the store's enum storage and value types.
    /// </summary>
    public IParameterSetter<IEvent>? Setter { get; set; }

    /// <summary>
    ///     The value as SQL when it does not come from the event: the text or number of a <c>SetValue()</c>, or
    ///     the 1 that <c>Increment(column)</c> and <c>Decrement(column)</c> add or subtract
    /// </summary>
    public string? Literal { get; init; }

    /// <summary>
    ///     True for <c>Decrement()</c>: the value is subtracted
    /// </summary>
    public bool Subtract { get; init; }

    /// <summary>
    ///     What <c>Increment(column)</c> and <c>Decrement(column)</c> start a new row at. They differ:
    ///     <c>Increment(column)</c> counts the event that creates the row and starts at 1,
    ///     <c>Decrement(column)</c> starts at 0.
    /// </summary>
    public string? InsertLiteral { get; init; }

    /// <summary>
    ///     The position of the column among the table's columns other than the primary key. Set when the
    ///     projection is compiled.
    /// </summary>
    public int ColumnIndex { get; set; } = -1;
}

internal interface IEventHandler
{
    Type EventType { get; }

    /// <summary>
    ///     Queue the statement for this one event
    /// </summary>
    void Handle(IDocumentOperations operations, IEvent e);

    void Compile(EventGraph events, Table table);

    /// <summary>
    ///     The name of the <c>mt_upsert_*</c> function this event type was written through before Marten 10.8, or
    ///     null when it never had one. Nothing calls the function any more.
    /// </summary>
    string? UpsertFunctionName(Table table);

    /// <summary>
    ///     Whether the event creates, updates or deletes the row. Known after <see cref="Compile" />.
    /// </summary>
    FlatTableEventKind Kind { get; }

    /// <summary>
    ///     Reads the primary key of the row from an event. Known after <see cref="Compile" />.
    /// </summary>
    IParameterSetter<IEvent> KeySetter { get; }

    /// <summary>
    ///     The members that lead from the event to the primary key of the row. Empty when the row is identified by
    ///     the event's stream.
    /// </summary>
    MemberInfo[] KeyMembers { get; }

    /// <summary>
    ///     The source of the primary key when it is more than a member of the event, as <c>x => x.Code.Trim()</c> is
    /// </summary>
    LambdaExpression? ComputedKey { get; }

    /// <summary>
    ///     What the event does to each column it maps, in the order the mappings were declared. Empty for a delete.
    /// </summary>
    IReadOnlyList<FlatTableColumnOp> Ops { get; }
}
