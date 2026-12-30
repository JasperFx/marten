#nullable enable
using System;
using System.Linq;
using Marten.Schema;
using Weasel.Postgresql;

namespace Marten.Events.Daemon.Switchover;

/// <summary>Where one of the two tables of a switch is kept.</summary>
internal enum TablePlace
{
    /// <summary>The schema the application reads and writes.</summary>
    Live,

    /// <summary>The schema a new copy is built in.</summary>
    Shadow,

    /// <summary>The schema that takes the table that was live before the switch.</summary>
    Retired
}

/// <summary>
///     marten#6519: one document table and the schemas its copies are in. The table has the same name in all three, and
///     so have its indexes and constraints, because those names only have to be unique within a schema.
/// </summary>
internal sealed record SwitchoverTable(string Name, string Live, string Shadow, string Retired)
{
    public static SwitchoverTable For(DocumentMapping mapping)
        => new(mapping.TableName.Name, mapping.DatabaseSchemaName, ShadowSchemaFor(mapping.DatabaseSchemaName),
            RetiredSchemaFor(mapping.DatabaseSchemaName));

    public static string ShadowSchemaFor(string schema) => PostgresqlIdentifier.Shorten(schema + "_shadow");
    public static string RetiredSchemaFor(string schema) => PostgresqlIdentifier.Shorten(schema + "_retired");

    public string SchemaOf(TablePlace place) => place switch
    {
        TablePlace.Live => Live,
        TablePlace.Shadow => Shadow,
        TablePlace.Retired => Retired,
        _ => throw new ArgumentOutOfRangeException(nameof(place), place, null)
    };

    public string In(TablePlace place) => Sql.Name(SchemaOf(place), Name);

    public override string ToString() => $"{Live}.{Name}";
}

/// <summary>Quoting for the statements of a switch, which are all made of names from the catalog.</summary>
internal static class Sql
{
    public static string Name(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    public static string Name(string schema, string name) => Name(schema) + "." + Name(name);
    public static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
    public static string Names(params string[] names) => string.Join(", ", names.Select(Name));
}
