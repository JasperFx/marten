using Weasel.Postgresql;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     #6468 / #6466: identifiers and literals the flat table functions write into their SQL
/// </summary>
internal static class FlatTableSql
{
    /// <summary>
    ///     Quoted when PostgreSQL would otherwise fold it to lower case (or it is a keyword), as Weasel writes the
    ///     table and its primary key constraint
    /// </summary>
    public static string Identifier(string name) => SchemaUtils.QuoteName(name);

    /// <summary>
    ///     A text literal, with any quote in the value doubled
    /// </summary>
    public static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
}
