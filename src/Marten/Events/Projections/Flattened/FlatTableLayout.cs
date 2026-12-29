#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     How far values added to a column can be combined before they are written
/// </summary>
internal enum FlatTableColumnClass
{
    /// <summary>
    ///     An integer or a numeric without a declared scale. Adding the sum of several values gives exactly what
    ///     adding them one after another gives.
    /// </summary>
    Exact,

    /// <summary>
    ///     A floating point column. One value can be added in a combined statement, but a sum of several rounds
    ///     differently from adding them one after another.
    /// </summary>
    Float,

    /// <summary>
    ///     Anything else, such as a numeric with a declared scale, where the value is rounded as it is stored
    /// </summary>
    Other
}

/// <summary>
///     How the values of a primary key are compared to find the events that write one row
/// </summary>
internal enum FlatTableKeyKind
{
    Unknown,
    Uuid,
    Text,
    Integer,
    Numeric,
    Boolean,
    Date,
    Timestamp,
    TimestampTz
}

/// <summary>
///     What an event can do to the constraints of a flat table
/// </summary>
internal enum FlatTableConstraintUse
{
    /// <summary>
    ///     Only updates columns that no unique index and no foreign key reads
    /// </summary>
    None,

    /// <summary>
    ///     Only updates, and changes a column of a foreign key, but none of a unique index
    /// </summary>
    ForeignKey,

    /// <summary>
    ///     Creates or deletes the row, or changes a column of a unique index
    /// </summary>
    Unique
}

internal sealed class FlatTableColumn
{
    public FlatTableColumn(TableColumn column)
    {
        Name = column.Name;
        Quoted = FlatTableSql.Identifier(column.Name);
        Type = column.Type;
        Class = FlatTableLayout.ClassOf(column.Type);
    }

    public string Name { get; }
    public string Quoted { get; }
    public string Type { get; }
    public FlatTableColumnClass Class { get; }
}

/// <summary>
///     The table of a flat table projection as the page writer and the SQL rebuild see it (#6521): its columns
///     other than the primary key, in the table's order, and whether the events of a page can be combined at all.
/// </summary>
internal sealed partial class FlatTableLayout
{
    private static readonly HashSet<string> ExactTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "smallint", "int2", "integer", "int", "int4", "bigint", "int8", "numeric", "decimal"
    };

    private static readonly HashSet<string> FloatTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "real", "float4", "double precision", "float8", "float"
    };

    // Types where a page can tell from the values in .NET whether two keys are one row in PostgreSQL
    private static readonly Dictionary<string, FlatTableKeyKind> KeyTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["uuid"] = FlatTableKeyKind.Uuid,
        ["text"] = FlatTableKeyKind.Text,
        ["varchar"] = FlatTableKeyKind.Text,
        ["character varying"] = FlatTableKeyKind.Text,
        ["smallint"] = FlatTableKeyKind.Integer,
        ["int2"] = FlatTableKeyKind.Integer,
        ["integer"] = FlatTableKeyKind.Integer,
        ["int"] = FlatTableKeyKind.Integer,
        ["int4"] = FlatTableKeyKind.Integer,
        ["bigint"] = FlatTableKeyKind.Integer,
        ["int8"] = FlatTableKeyKind.Integer,
        ["numeric"] = FlatTableKeyKind.Numeric,
        ["decimal"] = FlatTableKeyKind.Numeric,
        ["boolean"] = FlatTableKeyKind.Boolean,
        ["bool"] = FlatTableKeyKind.Boolean,
        ["date"] = FlatTableKeyKind.Date,
        ["timestamp"] = FlatTableKeyKind.Timestamp,
        ["timestamp without time zone"] = FlatTableKeyKind.Timestamp,
        ["timestamptz"] = FlatTableKeyKind.TimestampTz,
        ["timestamp with time zone"] = FlatTableKeyKind.TimestampTz
    };

    private readonly Dictionary<string, int> _indexes = new(StringComparer.OrdinalIgnoreCase);

    // By the position of the column: whether a unique index reads it, and whether a foreign key does
    private bool[] _unique = [];
    private bool[] _linked = [];

    private readonly Dictionary<IEventHandler, FlatTableConstraintUse> _constraintUse = new();

    public FlatTableLayout(Table table, bool useBatchedWrites)
    {
        Table = table;
        TableReference = table.Identifier.QualifiedName;
        ExistingRow = FlatTableSql.Identifier(table.Identifier.Name);

        var primaryKey = table.PrimaryKeyColumns.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Columns = table.Columns.Where(x => !primaryKey.Contains(x.Name)).Select(x => new FlatTableColumn(x))
            .ToArray();

        var duplicated = false;
        for (var i = 0; i < Columns.Length; i++)
        {
            duplicated |= !_indexes.TryAdd(Columns[i].Name, i);
        }

        if (table.PrimaryKeyColumns.Count != 1)
        {
            // Refused when the projection is validated
            QuotedPrimaryKey = QuotedPrimaryKeyName = PrimaryKeyType = string.Empty;
            WhyNotBatched = "the table does not have a single column primary key";
            return;
        }

        var key = table.ColumnFor(table.PrimaryKeyColumns[0])!;
        QuotedPrimaryKey = FlatTableSql.Identifier(key.Name);
        QuotedPrimaryKeyName = FlatTableSql.Identifier(table.PrimaryKeyName);
        PrimaryKeyType = key.Type;

        var keyType = key.Type.Trim();
        var sized = SizedTextType().Match(keyType);
        if (sized.Success)
        {
            KeyMaxLength = int.Parse(sized.Groups[1].Value);
            KeyKind = FlatTableKeyKind.Text;
        }
        else if (KeyTypes.TryGetValue(keyType, out var kind))
        {
            KeyKind = kind;
        }

        findConstraintColumns();

        if (!useBatchedWrites)
        {
            WhyNotBatched = $"{nameof(FlatTableProjection.UseBatchedWrites)} is false";
        }
        else if (duplicated)
        {
            WhyNotBatched = "two columns of the table differ only in the case of their names";
        }
        else if (KeyKind == FlatTableKeyKind.Unknown)
        {
            // For any other type, such as a case-insensitive text or a timestamp with a declared precision, two
            // different values in .NET can be one row in PostgreSQL, and a statement cannot write one row twice
            WhyNotBatched = $"the primary key column is a {key.Type}";
            CombinesConsecutiveEvents = true;
        }
        else if (OrderMatters(table) is { } reason)
        {
            WhyNotBatched = reason;
            KeepsConstraintOrder = true;
        }
    }

    private void findConstraintColumns()
    {
        _unique = new bool[Columns.Length];
        _linked = new bool[Columns.Length];

        foreach (var index in Table.Indexes.Where(x => x.IsUnique))
        {
            var parts = index.Columns;
            if (parts == null || parts.Length == 0)
            {
                // An index whose definition cannot be read here may depend on any column
                Array.Fill(_unique, true);
                continue;
            }

            foreach (var part in parts)
            {
                mark(_unique, part);
            }

            // The rows a partial index holds depend on the columns of its predicate
            if (!string.IsNullOrWhiteSpace(index.Mask)) markMentioned(_unique, index.Mask);
            if (!string.IsNullOrWhiteSpace(index.Predicate)) markMentioned(_unique, index.Predicate);
        }

        foreach (var foreignKey in Table.ForeignKeys)
        {
            foreach (var column in foreignKey.ColumnNames)
            {
                mark(_linked, column);
            }

            // Compared without the schema: a table of that name in another schema only costs some combining
            if (foreignKey.LinkedTable == null || string.Equals(foreignKey.LinkedTable.Name, Table.Identifier.Name,
                    StringComparison.OrdinalIgnoreCase))
            {
                ReferencesItself = true;
            }
        }

        // A generated column changes with the columns it is calculated from
        foreach (var column in Table.Columns)
        {
            var index = IndexOf(column.Name);
            if (index < 0 || (!_unique[index] && !_linked[index])) continue;

            foreach (var expression in column.ColumnChecks.Select(x => x.Declaration())
                         .Append(column.ComputedExpression ?? string.Empty))
            {
                if (_unique[index]) markMentioned(_unique, expression);
                if (_linked[index]) markMentioned(_linked, expression);
            }
        }
    }

    // One entry of a constraint: the name of a column, or an expression over columns
    private void mark(bool[] columns, string part)
    {
        var name = SchemaUtils.Unquote(part.Trim());
        var index = IndexOf(name);
        if (index >= 0)
        {
            columns[index] = true;
            return;
        }

        if (Table.PrimaryKeyColumns.Contains(name, StringComparer.OrdinalIgnoreCase)) return;

        if (!markMentioned(columns, part))
        {
            Array.Fill(columns, true);
        }
    }

    // A column can only be part of an expression by its name. A name that shows up as a part of something else
    // marks a column too many, which costs some combining and nothing more.
    private bool markMentioned(bool[] columns, string expression)
    {
        var any = false;
        for (var i = 0; i < Columns.Length; i++)
        {
            if (!expression.Contains(Columns[i].Name, StringComparison.OrdinalIgnoreCase)) continue;

            columns[i] = true;
            any = true;
        }

        return any;
    }

    /// <summary>
    ///     Work out what the events of a compiled event type can do to the table's constraints
    /// </summary>
    public void ReadConstraintUse(IEventHandler handler)
    {
        var use = FlatTableConstraintUse.None;

        if (OrderMatters(Table) != null)
        {
            if (handler.Kind != FlatTableEventKind.Update)
            {
                // Creates or removes a whole row
                use = FlatTableConstraintUse.Unique;
            }
            else
            {
                foreach (var op in handler.Ops)
                {
                    // A mapping or a table that is refused, and written by nothing
                    if (op.ColumnIndex < 0 || op.ColumnIndex >= _unique.Length) continue;

                    if (_unique[op.ColumnIndex])
                    {
                        use = FlatTableConstraintUse.Unique;
                        break;
                    }

                    if (_linked[op.ColumnIndex]) use = FlatTableConstraintUse.ForeignKey;
                }
            }
        }

        _constraintUse[handler] = use;
    }

    /// <summary>
    ///     What an event can do to the table's constraints
    /// </summary>
    public FlatTableConstraintUse ConstraintUseOf(IEventHandler handler) => _constraintUse[handler];

    /// <summary>
    ///     True when the table has a foreign key to itself. One row of a statement can then be what another row of
    ///     the same statement refers to.
    /// </summary>
    public bool ReferencesItself { get; private set; }

    /// <summary>
    ///     How the values of the primary key are compared
    /// </summary>
    public FlatTableKeyKind KeyKind { get; }

    // PostgreSQL counts microseconds from this moment, and Npgsql divides the ticks since then by 10
    private static readonly long PostgresEpochTicks = new DateTime(2000, 1, 1).Ticks;

    /// <summary>
    ///     A value that is equal for two keys exactly when PostgreSQL holds them as one row. False when that
    ///     cannot be said for this key.
    /// </summary>
    public bool TryReadKey(NpgsqlParameter parameter, out object? key)
    {
        key = null;

        switch (parameter.Value)
        {
            case Guid id when KeyKind == FlatTableKeyKind.Uuid:
                key = id;
                return true;

            // A key that is longer than the column is cut or refused
            case string text when KeyKind == FlatTableKeyKind.Text &&
                                  (KeyMaxLength == null || text.Length <= KeyMaxLength):
                key = text;
                return true;

            case long number when KeyKind == FlatTableKeyKind.Integer:
                key = number;
                return true;

            case int number when KeyKind == FlatTableKeyKind.Integer:
                key = (long)number;
                return true;

            case short number when KeyKind == FlatTableKeyKind.Integer:
                key = (long)number;
                return true;

            case decimal number when KeyKind == FlatTableKeyKind.Numeric:
                key = number;
                return true;

            case bool flag when KeyKind == FlatTableKeyKind.Boolean:
                key = flag;
                return true;

            case DateOnly date when KeyKind == FlatTableKeyKind.Date:
                key = date;
                return true;

            // The smallest and the largest value are written as -infinity and infinity
            case DateTimeOffset time when KeyKind == FlatTableKeyKind.TimestampTz &&
                                          time != DateTimeOffset.MinValue && time != DateTimeOffset.MaxValue:
                key = (time.UtcTicks - PostgresEpochTicks) / 10;
                return true;

            case DateTime time when KeyKind == FlatTableKeyKind.Timestamp &&
                                    parameter.NpgsqlDbType == NpgsqlDbType.Timestamp &&
                                    time != DateTime.MinValue && time != DateTime.MaxValue:
                key = (time.Ticks - PostgresEpochTicks) / 10;
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    ///     The reason the rows of the table have to be written in the order of the events, or null. Combined
    ///     statements, and the SQL rebuild, write the rows of a page in another order than the events happened in,
    ///     which a unique index or a foreign key can notice.
    /// </summary>
    public static string? OrderMatters(Table table)
    {
        if (table.Indexes.Any(x => x.IsUnique)) return "the table has a unique index";
        if (table.ForeignKeys.Any()) return "the table has a foreign key";

        return null;
    }

    /// <summary>
    ///     True when the events are written in their order, but events for the same row that follow each other
    ///     are still combined into one statement. That changes no order, and two keys that are equal in .NET are
    ///     the same row for any type of key.
    /// </summary>
    public bool CombinesConsecutiveEvents { get; private set; }

    /// <summary>
    ///     True when the table has a unique index or a foreign key: the events a constraint can notice are written
    ///     in their order, and the others are combined by row
    /// </summary>
    public bool KeepsConstraintOrder { get; private set; }

    public Table Table { get; }

    /// <summary>
    ///     The table with its schema, as it is named in a statement
    /// </summary>
    public string TableReference { get; }

    /// <summary>
    ///     The name by which a statement refers to the row as it was before the statement
    /// </summary>
    public string ExistingRow { get; }

    public string QuotedPrimaryKey { get; }
    public string QuotedPrimaryKeyName { get; }
    public string PrimaryKeyType { get; }

    /// <summary>
    ///     The columns other than the primary key, in the table's order
    /// </summary>
    public FlatTableColumn[] Columns { get; }

    /// <summary>
    ///     Null when the events of a page are combined by row and written in multi-row statements. Otherwise the
    ///     reason the events are written in the order they happened in. See
    ///     <see cref="KeepsConstraintOrder" /> and <see cref="CombinesConsecutiveEvents" /> for what is still
    ///     combined then.
    /// </summary>
    public string? WhyNotBatched { get; private set; }

    /// <summary>
    ///     Write every event by its own statement, for a reason only the mappings show
    /// </summary>
    public void DoNotBatch(string reason)
    {
        WhyNotBatched = reason;
        CombinesConsecutiveEvents = false;
        KeepsConstraintOrder = false;
    }

    /// <summary>
    ///     The declared length of a varchar primary key. A longer key is cut or refused by PostgreSQL, so a page
    ///     that has one is written in the order of its events.
    /// </summary>
    public int? KeyMaxLength { get; }

    public int IndexOf(string columnName)
    {
        return _indexes.TryGetValue(columnName, out var index) ? index : -1;
    }

    public static FlatTableColumnClass ClassOf(string type)
    {
        var normalized = Regex.Replace(type.Trim(), "\\s+", " ");
        if (ExactTypes.Contains(normalized)) return FlatTableColumnClass.Exact;
        if (FloatTypes.Contains(normalized)) return FlatTableColumnClass.Float;
        return FlatTableColumnClass.Other;
    }

    [GeneratedRegex(@"^(?:varchar|character varying)\s*\(\s*(\d+)\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex SizedTextType();
}
