#nullable enable
using System;
using System.Globalization;
using System.Linq;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Storage.Flattened;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     PostgreSQL's half of Weasel's flat table statement builder (<see cref="FlatTableStatementBuilder" />, #6521):
///     one inline statement per event type where there used to be a generated <c>mt_upsert_*</c> function.
/// </summary>
/// <remarks>
///     <para>
///         An event type that maps every column of the table other than the primary key gets
///         <c>INSERT ... ON CONFLICT ... DO UPDATE</c>. An event type that maps fewer gets a plain <c>UPDATE</c>, so
///         it can never create a half-filled row (#4255).
///     </para>
///     <para>
///         The statement repeats an event's value in the insert and in the update branch rather than reading it
///         back from <c>excluded</c>. <c>excluded</c> holds the value after it was converted to the column's type,
///         which is not what the function added to the existing row when the column has a declared scale.
///     </para>
/// </remarks>
internal sealed class PostgresqlFlatTableDialect: InlineFlatTableSqlDialect
{
    /// <summary>
    ///     Surrounds a parameter's index in the statement text. PostgreSQL accepts this character in no identifier
    ///     and no text value, so it cannot be part of anything else in the statement.
    /// </summary>
    internal const char ParameterMarker = '\u0001';

    public static readonly PostgresqlFlatTableDialect Instance = new();

    private PostgresqlFlatTableDialect(): base(PostgresqlDdlSyntax.Instance)
    {
    }

    public override string ParameterName(int index)
    {
        return string.Concat(ParameterMarker.ToString(), index.ToString(CultureInfo.InvariantCulture),
            ParameterMarker.ToString());
    }

    public override string TableReference(DbObjectName table)
    {
        return table.QualifiedName;
    }

    /// <summary>
    ///     The row as it was before the statement, which PostgreSQL names by the table's own name in both
    ///     <c>ON CONFLICT DO UPDATE</c> and <c>UPDATE</c>
    /// </summary>
    public override string ExistingRowReference(DbObjectName table, string columnName)
    {
        return $"{QuoteIdentifier(table.Name)}.{QuoteIdentifier(columnName)}";
    }

    protected override FlatTableUpsert WriteUpsert(FlatTableUpsertRequest request, FlatTableUpsertClauses clauses)
    {
        if (IsPartialMapping(request))
        {
            return FlatTableUpsert.Statement(
                $"UPDATE {TableReference(request.Identifier)} SET {clauses.UpdateAssignmentList} WHERE {clauses.QuotedPrimaryKey} = {clauses.PrimaryKeyParameter}");
        }

        return FlatTableUpsert.Statement(
            $"INSERT INTO {TableReference(request.Identifier)} ({clauses.InsertColumnList}) VALUES ({clauses.InsertValueList}) ON CONFLICT ON CONSTRAINT {QuoteIdentifier(request.Table.PrimaryKeyName)} DO UPDATE SET {clauses.UpdateAssignmentList}");
    }

    public override string BuildDelete(DbObjectName table, string primaryKeyColumn)
    {
        return $"delete from {TableReference(table)} where {QuoteIdentifier(primaryKeyColumn)} = {ParameterName(0)}";
    }

    /// <summary>
    ///     True when the event type maps only some of the table's columns other than the primary key. Such an event
    ///     only updates a row that exists (#4255).
    /// </summary>
    public static bool IsPartialMapping(FlatTableUpsertRequest request)
    {
        var mapped = request.Columns.Select(x => x.ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var primaryKey = request.Table.PrimaryKeyColumns.ToHashSet(StringComparer.OrdinalIgnoreCase);

        return request.Table.Columns
            .Where(x => !primaryKey.Contains(x.Name))
            .Any(x => !mapped.Contains(x.Name));
    }
}
