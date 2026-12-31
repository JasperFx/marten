#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using ImTools;
using JasperFx.Core.Reflection;
using Marten.Internal;
using Marten.Internal.ClosedShape;
using Marten.Schema;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     marten#6519: what a copy of <see cref="DocumentStore" /> reads and writes instead of the live tables. The document
///     types of one projection, or of every member of a composite, are stored in the tables of the copy. Everything else is
///     the live store's, also a document another projection writes and has a copy of at the same time.
/// </summary>
internal sealed class CopyTables: IProviderGraph
{
    private readonly IProviderGraph _live;
    private readonly TablePlace _place;
    private readonly IReadOnlyList<SwitchoverTable> _tables;
    private readonly ImHashMap<Type, IDocumentMapping> _mappings = ImHashMap<Type, IDocumentMapping>.Empty;
    private readonly System.Threading.Lock _lock = new();
    private ImHashMap<Type, object> _providers = ImHashMap<Type, object>.Empty;

    /// <param name="mappings">The live mappings of the document types the copy is of.</param>
    /// <param name="place">Where the copy's tables are: the shadow schema forward, the retired one when going back.</param>
    public CopyTables(IReadOnlyList<DocumentMapping> mappings, TablePlace place, IProviderGraph live)
    {
        _live = live;
        _place = place;
        _tables = mappings.Select(SwitchoverTable.For).ToList();
        Mappings = mappings.Zip(_tables, (mapping, table) => mapping.StoredIn(table.SchemaOf(place))).ToList();

        foreach (var mapping in Mappings)
        {
            _mappings = _mappings.AddOrUpdate(mapping.DocumentType, mapping);
            foreach (var subClass in mapping.SubClasses) _mappings = _mappings.AddOrUpdate(subClass.DocumentType, subClass);
        }
    }

    /// <summary>The live mappings again, with the schema of the copy.</summary>
    public IReadOnlyList<DocumentMapping> Mappings { get; }

    public DocumentProvider<T> StorageFor<T>() where T : notnull
    {
        if (_providers.TryFind(typeof(T), out var stored)) return stored.As<DocumentProvider<T>>();
        if (!_mappings.TryFind(typeof(T), out var mapping)) return _live.StorageFor<T>();

        lock (_lock)
        {
            if (_providers.TryFind(typeof(T), out stored)) return stored.As<DocumentProvider<T>>();

            var provider = mapping is SubClassMapping subClass
                ? ProviderGraph.BuildSubClassProvider<T>(this, subClass)
                : ClosedShapeRegistration.BuildSupportedProvider<T>((DocumentMapping)mapping);
            _providers = _providers.AddOrUpdate(typeof(T), provider);
            return provider;
        }
    }

    public void Append<T>(DocumentProvider<T> provider) where T : notnull
        => throw new NotSupportedException("The tables of a projection's copy can't be given another storage.");

    /// <summary>
    ///     The last line of defence. A statement of the copy that names a table of the projection anywhere else than in the
    ///     schema of the copy would mix the two, and nobody would notice. SQL written by hand is the likely case.
    /// </summary>
    public void AssertOnlyOwnTables(string sql)
    {
        foreach (var table in _tables)
        {
            for (var at = sql.IndexOf(table.Name, StringComparison.Ordinal); at >= 0; at = sql.IndexOf(table.Name, at + 1, StringComparison.Ordinal))
            {
                var end = at + table.Name.Length;
                if (at > 0 && isPartOfName(sql[at - 1]) || end < sql.Length && isPartOfName(sql[end])) continue;

                var start = at > 0 && sql[at - 1] == '"' ? at - 1 : at;
                if (start != at && end < sql.Length && sql[end] == '"') end++;

                if (start == 0 || sql[start - 1] != '.')
                {
                    // "mt_doc_trip.id" refers to a table that the statement names in full elsewhere
                    if (end < sql.Length && sql[end] == '.') continue;
                }
                else
                {
                    var schema = table.SchemaOf(_place);
                    var before = sql.AsSpan(0, start - 1);
                    if (before.EndsWith($"\"{schema}\"", StringComparison.Ordinal)) continue;
                    if (before.EndsWith(schema, StringComparison.Ordinal)
                        && (before.Length == schema.Length || !isPartOfName(before[^(schema.Length + 1)]) && before[^(schema.Length + 1)] != '"')) continue;
                }

                throw new InvalidOperationException(
                    $"A projection that is building a copy of its tables ran SQL that names {table.Name} outside of the copy's schema {table.SchemaOf(_place)}. " +
                    "That would mix the documents of the copy with the live ones. In a projection use the session it is given, and take the name of a table from the session's storage instead of writing it out. The statement: " + sql);
            }
        }
    }

    private static bool isPartOfName(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';
}
