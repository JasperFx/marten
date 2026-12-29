#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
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

    // Types where two keys that differ in .NET are two rows in PostgreSQL, and the other way around
    private static readonly HashSet<string> KeyTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "uuid", "text", "varchar", "character varying", "smallint", "int2", "integer", "int", "int4", "bigint", "int8"
    };

    private readonly Dictionary<string, int> _indexes = new(StringComparer.OrdinalIgnoreCase);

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
        }

        if (!useBatchedWrites)
        {
            WhyNotBatched = $"{nameof(FlatTableProjection.UseBatchedWrites)} is false";
        }
        else if (duplicated)
        {
            WhyNotBatched = "two columns of the table differ only in the case of their names";
        }
        else if (!sized.Success && !KeyTypes.Contains(keyType))
        {
            // For any other type, such as a timestamp or a case-insensitive text, two different values in .NET
            // can be one row in PostgreSQL, and a statement cannot write one row twice
            WhyNotBatched = $"the primary key column is a {key.Type}";
            CombinesConsecutiveEvents = true;
        }
        else if (OrderMatters(table) is { } reason)
        {
            WhyNotBatched = reason;
            CombinesConsecutiveEvents = true;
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
    ///     <see cref="CombinesConsecutiveEvents" /> for what is still combined then.
    /// </summary>
    public string? WhyNotBatched { get; private set; }

    /// <summary>
    ///     Write every event by its own statement, for a reason only the mappings show
    /// </summary>
    public void DoNotBatch(string reason)
    {
        WhyNotBatched = reason;
        CombinesConsecutiveEvents = false;
    }

    /// <summary>
    ///     The declared length of a varchar primary key. A longer key is cut or refused by PostgreSQL, so it is
    ///     left to its own statement.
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
