#nullable enable
using System;
using System.Threading;
using ImTools;
using Weasel.Postgresql;

namespace Marten.Schema.Identity;

/// <summary>
///     #6336: which column mappings on the process-wide <see cref="PostgresqlProvider.Instance" /> exist only
///     because some store called <see cref="StoreOptions.RegisterValueType(Type)" />.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="StoreOptions.RegisterValueType(Type)" /> teaches the Postgres provider the column type of a
///         value type (a <c>GuestEmail</c> wrapping a string is <c>text</c>), so that a duplicated field, an
///         upsert argument or a parameter built from it can infer an <c>NpgsqlDbType</c>. That provider is one
///         Weasel singleton per process, and much of the storage machinery that reads it (the id dialects, the
///         metadata and event columns) is static and has no store to ask. So the fact itself stays global: it
///         is a property of the type, the same in every store that registers it.
///     </para>
///     <para>
///         What must not be global is the <em>registration</em>. A store that never registered the type has to
///         see it as an ordinary child document, so LINQ compares its JSON (#6332) instead of casting it to a
///         scalar it was never stored as. Every place where a mapping changes how a store queries or maps a
///         member asks <see cref="StoreOptions.HasTypeMapping" /> or <see cref="StoreOptions.GetDatabaseType" />,
///         which hide a mapping recorded here from a store that has not registered the type itself.
///     </para>
///     <para>
///         A mapping that predates the registration (one the application added to the provider itself), and the
///         mapping a strong-typed or F# single-case union <em>identity</em> adds when a document chooses it as
///         its id, are not hidden. The id machinery is static per id type, so the id mapping is process-wide by
///         design and keeps the behaviour it always had.
///     </para>
/// </remarks>
internal static class ValueTypeColumnMappings
{
    private static readonly Lock _lock = new();

    // true: the provider maps the type only because a store registered it as a value type
    // false: the mapping is process-wide (it predated the registration, or an identity needs it)
    private static ImHashMap<Type, bool> _mappings = ImHashMap<Type, bool>.Empty;

    /// <summary>
    ///     Register the column mapping for a value type registered by one store, recording it as visible to
    ///     the stores that register the type only.
    /// </summary>
    public static void RegisterForValueType(Type outerType, string dbType, NpgsqlTypes.NpgsqlDbType? parameterType)
    {
        lock (_lock)
        {
            var mappings = Volatile.Read(ref _mappings);
            if (!mappings.TryFind(outerType, out _))
            {
                var predates = PostgresqlProvider.Instance.HasTypeMapping(outerType);
                Volatile.Write(ref _mappings, mappings.AddOrUpdate(outerType, !predates));
            }

            PostgresqlProvider.Instance.RegisterMapping(outerType, dbType, parameterType);
        }
    }

    /// <summary>
    ///     Record that an identity mapping for <paramref name="idType" /> is process-wide.
    /// </summary>
    public static void MarkProcessWide(Type idType)
    {
        lock (_lock)
        {
            Volatile.Write(ref _mappings, Volatile.Read(ref _mappings).AddOrUpdate(idType, false));
        }
    }

    /// <summary>
    ///     Is the provider's mapping for <paramref name="type" /> one that only stores registering the type
    ///     as a value type may see?
    /// </summary>
    public static bool IsPerStore(Type type)
    {
        return Volatile.Read(ref _mappings).TryFind(type, out var perStore) && perStore;
    }
}
