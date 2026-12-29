#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx.Events;
using Marten.Internal;
using Marten.Internal.Operations;
using Marten.Storage;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     SQL text with the values of events in it, in the order they are written
/// </summary>
internal sealed class FlatTableSqlFragment
{
    private readonly List<object> _parts = new();

    public FlatTableSqlFragment()
    {
    }

    public FlatTableSqlFragment(string text)
    {
        _parts.Add(text);
    }

    public int ParameterCount { get; private set; }

    /// <summary>
    ///     True when the fragment already calculates in the column's type
    /// </summary>
    public bool InColumnType { get; set; }

    /// <summary>
    ///     The text when the fragment is nothing but a value written into the projection, such as the text of a
    ///     <c>SetValue()</c>
    /// </summary>
    public string? Literal { get; init; }

    public FlatTableSqlFragment Append(string text)
    {
        _parts.Add(text);
        return this;
    }

    public FlatTableSqlFragment Append(IParameterSetter<IEvent> setter, IEvent source)
    {
        _parts.Add(new BoundValue(setter, source));
        ParameterCount++;
        return this;
    }

    public FlatTableSqlFragment Append(FlatTableSqlFragment other)
    {
        _parts.AddRange(other._parts);
        ParameterCount += other.ParameterCount;
        return this;
    }

    public void WriteTo(ICommandBuilder builder)
    {
        foreach (var part in _parts)
        {
            if (part is string text)
            {
                builder.Append(text);
            }
            else
            {
                var bound = (BoundValue)part;
                var parameter = builder.AppendParameter<object>(DBNull.Value, NpgsqlDbType.Text);
                bound.Setter.SetValue(parameter, bound.Source);
            }
        }
    }

    public override string ToString()
    {
        var builder = new StringBuilder();
        var number = 0;
        foreach (var part in _parts)
        {
            builder.Append(part is string text ? text : "$" + ++number);
        }

        return builder.ToString();
    }

    private sealed record BoundValue(IParameterSetter<IEvent> Setter, IEvent Source);
}

/// <summary>
///     One statement of a flat table projection that writes several rows
/// </summary>
internal sealed class FlatTableRowsOperation: IStorageOperation, Weasel.Storage.NoDataReturnedCall
{
    private readonly FlatTableSqlFragment _sql;

    public FlatTableRowsOperation(FlatTableSqlFragment sql)
    {
        _sql = sql;
    }

    /// <summary>
    ///     The statement with <c>$n</c> where a value goes. For diagnostics and tests.
    /// </summary>
    public string Sql => _sql.ToString();

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        _sql.WriteTo(builder);
    }

    public Type DocumentType => typeof(StorageFeatures);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    public OperationRole Role()
    {
        return OperationRole.Other;
    }
}

/// <summary>
///     Writes the events of one page, or of one unit of work, to the table of a flat table projection (#6521).
/// </summary>
/// <remarks>
///     <para>
///         The events are grouped by the row they write. The changes to one row are combined into one change,
///         and the rows that change in the same way are written by one statement with a row of values each. Rows
///         are independent of each other, so the order between rows does not matter. The order within a row
///         does, and combining keeps it.
///     </para>
///     <para>
///         A row is combined only where the combined change writes exactly what the events would have written
///         one after another. Where it would not, the events of that row are written by one statement each, in
///         their order. That is the case when
///     </para>
///     <list type="bullet">
///         <item>several values are added to a column that is not an integer or a numeric without a scale,
///         because a floating point sum depends on the order and a numeric with a scale is rounded each time
///         it is stored;</item>
///         <item>an event that cannot create the row changes a column before the event that creates it, because
///         the result then depends on whether the row was there;</item>
///         <item>the key of the row is null.</item>
///     </list>
///     <para>
///         In a table with a unique index or a foreign key, a constraint can notice the order of two rows. The
///         events a constraint can notice are the ones that create or delete a row, and the ones that change a
///         column of the constraint. They keep their order among each other, and none of them is dropped in favor
///         of a later one, so every value a constraint would have checked is still checked, and in the same
///         order. All other events are combined by row: each moves back to the last such event of its own row,
///         or to the start of the page. That passes only events for other rows, which it has nothing to do with.
///         Neighbours in the kept order are written by one statement only when that statement cannot tell the
///         difference:
///     </para>
///     <list type="bullet">
///         <item>Events that create rows, by an INSERT with several rows. PostgreSQL inserts the rows of a list
///         of values from first to last and checks a unique index as it writes each row.</item>
///         <item>Events that delete rows. Deleting can free a value of a unique index and never takes one.</item>
///         <item>Events that update a column of a foreign key and none of a unique index. The rows a foreign
///         key refers to do not change here. An UPDATE of several rows has no order of its own, so a change to
///         a column of a unique index is always a statement by itself.</item>
///         <item>None of these when the table has a foreign key to itself. A foreign key is checked at the end
///         of a statement, and would find a row that was inserted after the one that refers to it.</item>
///     </list>
///     <para>
///         When the key has a type whose values PostgreSQL may compare differently than .NET does, or a key in the
///         page is longer than its column, the page is written in the order of its events. There, only events for
///         one row that follow each other directly are combined.
///     </para>
/// </remarks>
internal static class FlatTablePageWriter
{
    // PostgreSQL allows 65535 parameters in a statement. A statement stays well below that.
    internal const int MaxParametersPerStatement = 8000;
    internal const int MaxRowsPerStatement = 1000;

    private const string ValuesAlias = "mt_v";
    private const string ShapesAlias = "mt_s";

    public static void Write(FlatTableLayout layout, ImHashMap<Type, IEventHandler> handlers,
        IDocumentOperations operations, IReadOnlyList<IEvent> events)
    {
        if (events.Count >= 2 && layout.WhyNotBatched != null && layout.CombinesConsecutiveEvents)
        {
            writeInOrder(layout, handlers, operations, events);
            return;
        }

        if (events.Count < 2 || (layout.WhyNotBatched != null && !layout.KeepsConstraintOrder))
        {
            writeOneByOne(handlers, operations, events);
            return;
        }

        var changes = new List<Change>(events.Count);
        var scratch = new NpgsqlParameter();

        foreach (var e in events)
        {
            if (!handlers.TryFind(e.EventType, out var handler)) continue;

            scratch.Value = null;
            handler.KeySetter.SetValue(scratch, e);

            object? key = null;
            if (scratch.Value != null && scratch.Value is not DBNull && !layout.TryReadKey(scratch, out key))
            {
                // Nothing here says which other events write the same row
                writeInOrder(layout, handlers, operations, events);
                return;
            }

            changes.Add(new Change(handler, e, key));
        }

        if (changes.Count < 2)
        {
            foreach (var change in changes) change.Handler.Handle(operations, change.Event);
            return;
        }

        if (layout.KeepsConstraintOrder)
        {
            writeInConstraintOrder(layout, operations, changes);
        }
        else
        {
            writeByRow(layout, operations, changes);
        }
    }

    // One event of the page. The key is null when the event has none.
    private readonly record struct Change(IEventHandler Handler, IEvent Event, object? Key);

    // For a table without a unique index or a foreign key: everything that happens to a row is one change, and
    // the rows that change in the same way are one statement
    private static void writeByRow(FlatTableLayout layout, IDocumentOperations operations, List<Change> changes)
    {
        var rows = new Dictionary<object, Row>();
        var ordered = new List<Row>();

        // Events that are not combined: in their order, each by its own statement
        var single = new List<(IEventHandler Handler, IEvent Event)>();

        foreach (var (handler, e, key) in changes)
        {
            if (key == null)
            {
                single.Add((handler, e));
                continue;
            }

            if (!rows.TryGetValue(key, out var row))
            {
                row = new Row(layout.Columns.Length, handler.KeySetter, e);
                rows.Add(key, row);
                ordered.Add(row);
            }

            row.Events.Add((handler, e));
        }

        writeRows(layout, operations, ordered, single);
    }

    // For a table with a unique index or a foreign key. See the remarks of the class for the rule.
    private static void writeInConstraintOrder(FlatTableLayout layout, IDocumentOperations operations,
        List<Change> changes)
    {
        // The last step of each row so far. The events after it that no constraint can notice are part of it.
        var last = new Dictionary<object, Row>();

        // The events before the first one of their row that a constraint can notice
        var first = new List<Row>();

        // One step for each event a constraint can notice, in the order of the events
        var steps = new List<(Row Row, object? Key, FlatTableConstraintUse Use)>();

        foreach (var (handler, e, key) in changes)
        {
            var use = layout.ConstraintUseOf(handler);

            if (key != null && use == FlatTableConstraintUse.None)
            {
                if (!last.TryGetValue(key, out var current))
                {
                    current = new Row(layout.Columns.Length, handler.KeySetter, e);
                    last.Add(key, current);
                    first.Add(current);
                }

                current.Events.Add((handler, e));
                continue;
            }

            var step = new Row(layout.Columns.Length, handler.KeySetter, e);
            step.Events.Add((handler, e));
            steps.Add((step, key, use));
            if (key != null) last[key] = step;
        }

        writeRows(layout, operations, first, []);

        // Neighbours that one statement can write
        var group = new List<Row>();
        var keys = new HashSet<object>();

        foreach (var (step, key, use) in steps)
        {
            if (key != null) fold(layout, step);

            var alone = key == null || step.Irreducible || layout.ReferencesItself ||
                        (!step.Deleted && !step.IsUpsert && use == FlatTableConstraintUse.Unique);

            if (group.Count > 0 && (alone || !isSameKindOfChange(group[0], step) || keys.Contains(key!)))
            {
                writeGroup(layout, operations, group);
                group.Clear();
                keys.Clear();
            }

            if (alone)
            {
                writeAlone(layout, operations, step, key != null);
                continue;
            }

            group.Add(step);
            keys.Add(key!);
        }

        writeGroup(layout, operations, group);
    }

    private static bool isSameKindOfChange(Row left, Row right)
    {
        // An INSERT can hold rows that change an existing row in different ways. Splitting it by those ways would
        // change the order of the rows.
        if (left.IsUpsert && right.IsUpsert) return true;

        return left.IsUpsert == right.IsUpsert && left.Deleted == right.Deleted && left.Shape == right.Shape;
    }

    private static void writeGroup(FlatTableLayout layout, IDocumentOperations operations, List<Row> group)
    {
        if (group.Count == 0) return;

        if (group.Count == 1)
        {
            writeAlone(layout, operations, group[0], true);
            return;
        }

        writeFolded(layout, operations, group);
    }

    // The events of one row, which are folded already when they can be
    private static void writeAlone(FlatTableLayout layout, IDocumentOperations operations, Row row, bool folded)
    {
        if (folded && !row.Irreducible && row.Events.Count > 1)
        {
            writeFolded(layout, operations, [row]);
            return;
        }

        foreach (var (handler, e) in row.Events)
        {
            handler.Handle(operations, e);
        }
    }

    // Rows of one kind of change: all deletes, all updates that change the same columns, or all upserts
    private static void writeFolded(FlatTableLayout layout, IDocumentOperations operations, List<Row> rows)
    {
        if (rows[0].Deleted) writeDeletes(layout, operations, rows);
        if (rows[0].Shape == null) return;

        if (rows[0].IsUpsert)
        {
            writeUpserts(layout, operations, rows);
        }
        else
        {
            writeUpdates(layout, operations, rows);
        }
    }

    // Rows of which none depends on another, with all their events
    private static void writeRows(FlatTableLayout layout, IDocumentOperations operations, List<Row> ordered,
        List<(IEventHandler Handler, IEvent Event)> single)
    {
        var deletes = new List<Row>();
        var upserts = new Dictionary<string, List<Row>>();
        var updates = new Dictionary<string, List<Row>>();

        foreach (var row in ordered)
        {
            fold(layout, row);

            if (row.Irreducible)
            {
                // A row whose events are written one by one. No other statement touches the row.
                single.AddRange(row.Events);
                continue;
            }

            if (row.Deleted)
            {
                deletes.Add(row);
            }

            if (row.Shape == null) continue;

            var groups = row.IsUpsert ? upserts : updates;
            if (!groups.TryGetValue(row.Shape, out var group))
            {
                group = new List<Row>();
                groups.Add(row.Shape, group);
            }

            group.Add(row);
        }

        // A row that was deleted and created again in the page is in both lists, so the deletes go first
        writeDeletes(layout, operations, deletes);

        foreach (var group in upserts.Values)
        {
            writeUpserts(layout, operations, group);
        }

        foreach (var group in updates.Values)
        {
            writeUpdates(layout, operations, group);
        }

        foreach (var (handler, e) in single)
        {
            handler.Handle(operations, e);
        }
    }

    private static void writeOneByOne(ImHashMap<Type, IEventHandler> handlers, IDocumentOperations operations,
        IReadOnlyList<IEvent> events)
    {
        foreach (var e in events)
        {
            if (handlers.TryFind(e.EventType, out var handler))
            {
                handler.Handle(operations, e);
            }
        }
    }

    // For keys that cannot be compared here: events for one row that follow each other are combined into one
    // statement, and nothing else is. No statement moves ahead of another row's. An event a constraint can notice
    // starts a new statement, so that no value the constraint would have checked is lost.
    private static void writeInOrder(FlatTableLayout layout, ImHashMap<Type, IEventHandler> handlers,
        IDocumentOperations operations, IReadOnlyList<IEvent> events)
    {
        var scratch = new NpgsqlParameter();
        Row? run = null;
        object? runKey = null;

        foreach (var e in events)
        {
            if (!handlers.TryFind(e.EventType, out var handler)) continue;

            scratch.Value = null;
            handler.KeySetter.SetValue(scratch, e);
            var key = scratch.Value;

            if (key == null || key is DBNull)
            {
                flush(layout, operations, run);
                run = null;
                handler.Handle(operations, e);
                continue;
            }

            // Two keys that are equal here are the same row, whatever the type of the key
            if (run == null || !Equals(runKey, key) ||
                layout.ConstraintUseOf(handler) != FlatTableConstraintUse.None)
            {
                flush(layout, operations, run);
                run = new Row(layout.Columns.Length, handler.KeySetter, e);
                runKey = key;
            }

            run.Events.Add((handler, e));
        }

        flush(layout, operations, run);
    }

    private static void flush(FlatTableLayout layout, IDocumentOperations operations, Row? run)
    {
        if (run == null) return;

        if (run.Events.Count > 1)
        {
            fold(layout, run);
        }

        writeAlone(layout, operations, run, run.Events.Count > 1);
    }

    private enum Mode
    {
        Keep,
        Set,
        Add
    }

    private sealed class Row
    {
        public Row(int columns, IParameterSetter<IEvent> keySetter, IEvent first)
        {
            Present = new Mode[columns];
            PresentValue = new FlatTableSqlFragment?[columns];
            Adds = new int[columns];
            SetSinceCreation = new bool[columns];
            AddBeforeCreation = new bool[columns];
            Offset = new bool[columns];
            Absent = new FlatTableSqlFragment?[columns];
            KeySetter = keySetter;
            First = first;
        }

        public IParameterSetter<IEvent> KeySetter { get; }
        public IEvent First { get; }
        public List<(IEventHandler Handler, IEvent Event)> Events { get; } = new();

        // What the events do to a row that was there before them
        public Mode[] Present { get; }
        public FlatTableSqlFragment?[] PresentValue { get; }
        public int[] Adds { get; }
        public bool[] SetSinceCreation { get; }
        public bool[] AddBeforeCreation { get; }

        // True when the event that creates the row is a Decrement(column): the new row starts at 0, an existing
        // row loses 1
        public bool[] Offset { get; }

        // What the row holds when the events create it
        public FlatTableSqlFragment?[] Absent { get; }

        public bool Deleted { get; set; }
        public bool Created { get; set; }
        public bool Irreducible { get; set; }

        public string? Shape { get; set; }
        public bool IsUpsert { get; set; }

        public void Reset()
        {
            Array.Clear(Present);
            Array.Clear(PresentValue);
            Array.Clear(Adds);
            Array.Clear(SetSinceCreation);
            Array.Clear(AddBeforeCreation);
            Array.Clear(Offset);
            Array.Clear(Absent);
            Created = false;
        }

        public FlatTableSqlFragment Key()
        {
            return new FlatTableSqlFragment().Append(KeySetter, First);
        }
    }

    private static FlatTableSqlFragment valueOf(FlatTableColumnOp op, IEvent e)
    {
        return op.Setter != null
            ? new FlatTableSqlFragment().Append(op.Setter, e)
            : new FlatTableSqlFragment(op.Literal!) { Literal = op.IsSet ? op.Literal : null };
    }

    // previous + value or previous - value, calculated and rounded as the column would have stored it
    private static FlatTableSqlFragment chain(FlatTableSqlFragment previous, FlatTableColumnOp op, IEvent e,
        string columnType)
    {
        var result = new FlatTableSqlFragment("CAST(");
        appendInColumnType(result, previous, columnType);
        result.Append(op.Subtract ? " - " : " + ").Append(valueOf(op, e)).Append(" AS ").Append(columnType)
            .Append(")");
        result.InColumnType = true;
        return result;
    }

    private static void appendInColumnType(FlatTableSqlFragment target, FlatTableSqlFragment value, string columnType)
    {
        if (value.InColumnType)
        {
            target.Append(value);
        }
        else
        {
            target.Append("CAST(").Append(value).Append(" AS ").Append(columnType).Append(")");
        }
    }

    private static void fold(FlatTableLayout layout, Row row)
    {
        foreach (var (handler, e) in row.Events)
        {
            if (handler.Kind == FlatTableEventKind.Delete)
            {
                row.Reset();
                row.Deleted = true;
                continue;
            }

            var creates = handler.Kind == FlatTableEventKind.Upsert && !row.Created;

            // After a delete the row is known to be gone, so only what the events create matters
            if (!row.Deleted)
            {
                foreach (var op in handler.Ops)
                {
                    applyToPresent(layout, row, op, e, creates);
                }
            }

            if (creates)
            {
                row.Created = true;
                foreach (var op in handler.Ops)
                {
                    row.Absent[op.ColumnIndex] = op.IsSet ? valueOf(op, e) : startingValue(op, e);
                }
            }
            else if (row.Created)
            {
                foreach (var op in handler.Ops)
                {
                    var column = op.ColumnIndex;
                    row.Absent[column] = op.IsSet
                        ? valueOf(op, e)
                        : chain(row.Absent[column]!, op, e, layout.Columns[column].Type);
                }
            }

            // An event that cannot create the row, before any that can: nothing happens when the row is not there
        }

        classify(layout, row);
    }

    // What an Increment() or Decrement() gives the column of a row it creates
    private static FlatTableSqlFragment startingValue(FlatTableColumnOp op, IEvent e)
    {
        if (op.Setter == null)
        {
            return new FlatTableSqlFragment(op.InsertLiteral!);
        }

        var value = new FlatTableSqlFragment();
        if (op.Subtract) value.Append("-");
        return value.Append(op.Setter, e);
    }

    private static void applyToPresent(FlatTableLayout layout, Row row, FlatTableColumnOp op, IEvent e,
        bool creates)
    {
        var column = op.ColumnIndex;

        if (op.IsSet)
        {
            row.Present[column] = Mode.Set;
            row.PresentValue[column] = valueOf(op, e);
            row.Adds[column] = 0;
            row.SetSinceCreation[column] = creates || row.Created;
            return;
        }

        switch (row.Present[column])
        {
            case Mode.Keep:
                var first = new FlatTableSqlFragment();
                if (op.Subtract) first.Append("-");
                first.Append(valueOf(op, e));

                row.Present[column] = Mode.Add;
                row.PresentValue[column] = first;
                row.Adds[column] = 1;

                if (creates)
                {
                    row.Offset[column] = op.Setter == null && op.Subtract;
                }
                else if (!row.Created)
                {
                    row.AddBeforeCreation[column] = true;
                }

                break;

            case Mode.Set:
                row.PresentValue[column] = chain(row.PresentValue[column]!, op, e, layout.Columns[column].Type);
                break;

            case Mode.Add:
                var sum = new FlatTableSqlFragment { InColumnType = true };
                appendInColumnType(sum, row.PresentValue[column]!, layout.Columns[column].Type);
                sum.Append(op.Subtract ? " - " : " + ").Append(valueOf(op, e));

                row.PresentValue[column] = sum;
                row.Adds[column]++;

                // The event that creates the row adds to a column an earlier event already added to
                if (creates) row.AddBeforeCreation[column] = true;

                break;
        }
    }

    private static void classify(FlatTableLayout layout, Row row)
    {
        var shape = new StringBuilder();

        if (row.Created)
        {
            row.IsUpsert = true;
            shape.Append("U:");

            for (var i = 0; i < layout.Columns.Length; i++)
            {
                if (row.Absent[i] == null)
                {
                    // Does not happen: an event that creates the row maps every column
                    row.Irreducible = true;
                    return;
                }

                if (row.Deleted)
                {
                    // The row was deleted in this page, so the statement only ever inserts
                    shape.Append('S');
                    continue;
                }

                switch (row.Present[i])
                {
                    case Mode.Set when row.SetSinceCreation[i]:
                        shape.Append('S');
                        break;

                    case Mode.Add when !row.AddBeforeCreation[i] && canAdd(layout.Columns[i], row.Adds[i], true):
                        shape.Append(row.Offset[i] ? 'M' : 'A');
                        break;

                    default:
                        row.Irreducible = true;
                        return;
                }
            }

            row.Shape = shape.ToString();
            return;
        }

        if (row.Deleted)
        {
            // Deleted and not created again
            return;
        }

        shape.Append("P:");
        var any = false;
        for (var i = 0; i < layout.Columns.Length; i++)
        {
            switch (row.Present[i])
            {
                case Mode.Keep:
                    shape.Append('K');
                    break;

                case Mode.Set:
                    any = true;
                    var literal = row.PresentValue[i]!.Literal;
                    if (literal != null)
                    {
                        // Part of the statement and not of the row's values, as the type of a bare text in a
                        // list of values is not the column's
                        shape.Append('L').Append(literal.Length).Append(':').Append(literal);
                    }
                    else
                    {
                        shape.Append('S');
                    }

                    break;

                case Mode.Add:
                    any = true;
                    if (!canAdd(layout.Columns[i], row.Adds[i], false))
                    {
                        row.Irreducible = true;
                        return;
                    }

                    shape.Append('A');
                    break;
            }
        }

        if (any)
        {
            row.Shape = shape.ToString();
        }
    }

    private static bool canAdd(FlatTableColumn column, int adds, bool throughExcluded)
    {
        return column.Class switch
        {
            FlatTableColumnClass.Exact => true,
            FlatTableColumnClass.Float => adds == 1,

            // "excluded" holds the value rounded to the column's scale, which is not what is added when the event
            // is written by itself
            _ => adds == 1 && !throughExcluded
        };
    }

    private static IEnumerable<List<Row>> chunk(List<Row> rows, Func<Row, int> parameters)
    {
        var current = new List<Row>();
        var count = 0;

        foreach (var row in rows)
        {
            var needed = parameters(row);
            if (current.Count > 0 &&
                (current.Count >= MaxRowsPerStatement || count + needed > MaxParametersPerStatement))
            {
                yield return current;
                current = new List<Row>();
                count = 0;
            }

            current.Add(row);
            count += needed;
        }

        if (current.Count > 0) yield return current;
    }

    private static void writeDeletes(FlatTableLayout layout, IDocumentOperations operations, List<Row> rows)
    {
        if (rows.Count == 0) return;

        foreach (var group in chunk(rows, _ => 1))
        {
            var sql = new FlatTableSqlFragment($"delete from {layout.TableReference} where {layout.QuotedPrimaryKey} in (");
            for (var i = 0; i < group.Count; i++)
            {
                if (i > 0) sql.Append(", ");
                sql.Append(group[i].Key());
            }

            sql.Append(")");
            operations.QueueOperation(new FlatTableRowsOperation(sql));
        }
    }

    private static int parameterCount(FlatTableSqlFragment?[] values)
    {
        var count = 1;
        foreach (var value in values)
        {
            if (value != null) count += value.ParameterCount;
        }

        return count;
    }

    private static void writeUpserts(FlatTableLayout layout, IDocumentOperations operations, List<Row> rows)
    {
        // Rows of several shapes have their key in the statement a second time
        var mixed = rows.Exists(x => x.Shape != rows[0].Shape);

        foreach (var group in chunk(rows, x => parameterCount(x.Absent) + (mixed ? 1 : 0)))
        {
            var sql = new FlatTableSqlFragment($"INSERT INTO {layout.TableReference} ({layout.QuotedPrimaryKey}");
            foreach (var column in layout.Columns)
            {
                sql.Append(", ").Append(column.Quoted);
            }

            sql.Append(") VALUES ");

            for (var i = 0; i < group.Count; i++)
            {
                if (i > 0) sql.Append(", ");

                sql.Append("(").Append(group[i].Key());
                foreach (var value in group[i].Absent)
                {
                    sql.Append(", ").Append(value!);
                }

                sql.Append(")");
            }

            sql.Append($" ON CONFLICT ON CONSTRAINT {layout.QuotedPrimaryKeyName} DO UPDATE SET ");

            appendAssignments(layout, sql, group);

            operations.QueueOperation(new FlatTableRowsOperation(sql));
        }
    }

    // What an upsert does to a row that is there
    private static void appendAssignments(FlatTableLayout layout, FlatTableSqlFragment sql, List<Row> group)
    {
        var shapes = group.GroupBy(x => x.Shape!).ToList();
        var different = new List<int>();

        var assigned = false;
        for (var i = 0; i < layout.Columns.Length; i++)
        {
            if (shapes.Exists(x => modeOf(x, i) != modeOf(shapes[0], i)))
            {
                different.Add(i);
                continue;
            }

            if (assigned) sql.Append(", ");
            assigned = true;
            sql.Append(layout.Columns[i].Quoted).Append(" = ").Append(newValue(layout, i, modeOf(shapes[0], i)));
        }

        if (different.Count == 0) return;

        // The rows of the first shape are the ELSE. The rows of every other shape are found by their key.
        if (assigned) sql.Append(", ");
        sql.Append("(").Append(string.Join(", ", different.Select(i => layout.Columns[i].Quoted))).Append(") = (SELECT ");

        for (var d = 0; d < different.Count; d++)
        {
            if (d > 0) sql.Append(", ");

            sql.Append("CASE");
            for (var s = 1; s < shapes.Count; s++)
            {
                sql.Append($" WHEN {ShapesAlias}.s{s} THEN ")
                    .Append(newValue(layout, different[d], modeOf(shapes[s], different[d])));
            }

            sql.Append(" ELSE ").Append(newValue(layout, different[d], modeOf(shapes[0], different[d]))).Append(" END");
        }

        sql.Append(" FROM (SELECT ");
        for (var s = 1; s < shapes.Count; s++)
        {
            if (s > 1) sql.Append(", ");

            sql.Append($"excluded.{layout.QuotedPrimaryKey} IN (");
            var first = true;
            foreach (var row in shapes[s])
            {
                if (!first) sql.Append(", ");
                first = false;
                sql.Append(row.Key());
            }

            sql.Append($") AS s{s}");
        }

        sql.Append($") AS {ShapesAlias})");
    }

    // The part of the shape for one column. "U:" is in front of the columns.
    private static char modeOf(IGrouping<string, Row> shape, int column) => shape.Key[column + 2];

    private static string newValue(FlatTableLayout layout, int index, char mode)
    {
        var column = layout.Columns[index].Quoted;
        return mode switch
        {
            'S' => $"excluded.{column}",
            'A' => $"{layout.ExistingRow}.{column} + excluded.{column}",

            // A new row starts at 0 where an existing row loses 1
            _ => $"{layout.ExistingRow}.{column} + excluded.{column} - 1"
        };
    }

    private static void writeUpdates(FlatTableLayout layout, IDocumentOperations operations, List<Row> rows)
    {
        var first = rows[0];

        foreach (var group in chunk(rows, x => parameterCount(x.PresentValue)))
        {
            var sql = new FlatTableSqlFragment($"UPDATE {layout.TableReference} SET ");
            var names = new StringBuilder(layout.QuotedPrimaryKey);

            var assigned = false;
            for (var i = 0; i < layout.Columns.Length; i++)
            {
                if (first.Present[i] == Mode.Keep) continue;

                if (assigned) sql.Append(", ");
                assigned = true;

                var column = layout.Columns[i].Quoted;
                var literal = first.PresentValue[i]!.Literal;

                if (first.Present[i] == Mode.Add)
                {
                    sql.Append($"{column} = {layout.ExistingRow}.{column} + {ValuesAlias}.{column}");
                    names.Append(", ").Append(column);
                }
                else if (literal != null)
                {
                    sql.Append($"{column} = {literal}");
                }
                else
                {
                    sql.Append($"{column} = {ValuesAlias}.{column}");
                    names.Append(", ").Append(column);
                }
            }

            sql.Append(" FROM (VALUES ");

            for (var r = 0; r < group.Count; r++)
            {
                if (r > 0) sql.Append(", ");

                var row = group[r];
                sql.Append("(").Append(row.Key());
                for (var i = 0; i < layout.Columns.Length; i++)
                {
                    if (row.Present[i] == Mode.Keep) continue;
                    if (row.Present[i] == Mode.Set && row.PresentValue[i]!.Literal != null) continue;

                    sql.Append(", ").Append(row.PresentValue[i]!);
                }

                sql.Append(")");
            }

            sql.Append($") AS {ValuesAlias} ({names}) WHERE {layout.ExistingRow}.{layout.QuotedPrimaryKey} = {ValuesAlias}.{layout.QuotedPrimaryKey}");

            operations.QueueOperation(new FlatTableRowsOperation(sql));
        }
    }
}
