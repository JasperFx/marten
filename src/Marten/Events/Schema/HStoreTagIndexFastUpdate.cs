#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;
using DbDataReader = System.Data.Common.DbDataReader;

namespace Marten.Events.Schema;

/// <summary>
///     Turns <c>fastupdate</c> off on the HStore tag index of an event store that already has one. With it on,
///     PostgreSQL keeps new entries in an unsorted pending list that every tag read scans from start to end, up to
///     4 MB of it, and the append that finds the list full pays for moving all of it into the index.
/// </summary>
/// <remarks>
///     <para>
///         A new index is created with the option, see <see cref="EventsTable" />. This is for the indexes that are
///         there already: Weasel answers any difference in an index with a drop and a rebuild, which blocks writes to
///         <c>mt_events</c> for as long as the build takes, where changing the option does not touch what is stored.
///     </para>
///     <para>
///         PostgreSQL refuses <c>ALTER INDEX ... SET</c> on the parent index of a partitioned table, so the index of
///         every partition is changed instead.
///     </para>
/// </remarks>
internal class HStoreTagIndexFastUpdate: ISchemaObject
{
    private const string Parameter = "fastupdate";

    private readonly string _schemaName;

    public HStoreTagIndexFastUpdate(string schemaName)
    {
        _schemaName = schemaName;
        Identifier = new PostgresqlObjectName(schemaName, EventGraph.HStoreTagIndexName + "_fastupdate");
    }

    public DbObjectName Identifier { get; }

    /// <summary>
    ///     Declare the option on the index Marten is about to create.
    /// </summary>
    public static void TurnOff(IndexDefinition index) => index.StorageParameters[Parameter] = "off";

    /// <summary>
    ///     Make the index read from the database agree with the declared one on this option alone, so that Weasel does
    ///     not rebuild it for a difference this object takes care of. True if it did not agree already.
    /// </summary>
    public static bool Reconcile(Table expected, Table actual)
    {
        var declared = expected.Indexes.FirstOrDefault(x => x.Name == EventGraph.HStoreTagIndexName);
        var existing = actual.Indexes.FirstOrDefault(x => x.Name == EventGraph.HStoreTagIndexName);
        if (declared == null || existing == null) return false;

        if (Equals(existing.StorageParameters[Parameter], declared.StorageParameters[Parameter])) return false;

        existing.StorageParameters[Parameter] = declared.StorageParameters[Parameter];
        return true;
    }

    public void WriteCreateStatement(Migrator migrator, TextWriter writer)
    {
        // Nothing: a script that creates the event store creates the index with the option
    }

    public void WriteDropStatement(Migrator rules, TextWriter writer)
    {
        // Nothing to drop
    }

    public void ConfigureQueryCommand(DbCommandBuilder builder)
    {
        builder.Append(
            "with recursive tag_index(oid) as (select c.oid from pg_class c join pg_namespace n on n.oid = c.relnamespace " +
            "where c.relkind in ('i', 'I') and n.nspname = ");
        builder.AppendParameter(_schemaName);
        builder.Append(" and c.relname = ");
        builder.AppendParameter(EventGraph.HStoreTagIndexName);
        builder.Append(
            " union all select i.inhrelid from pg_inherits i join tag_index t on i.inhparent = t.oid) " +
            "select format('%I.%I', n.nspname, c.relname) from tag_index t join pg_class c on c.oid = t.oid " +
            "join pg_namespace n on n.oid = c.relnamespace where c.relkind = 'i' " +
            $"and not coalesce(c.reloptions @> array['{Parameter}=off'], false) order by 1;");
    }

    public async Task<ISchemaObjectDelta> CreateDeltaAsync(DbDataReader reader, CancellationToken ct = default)
    {
        var indexes = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            indexes.Add(await reader.GetFieldValueAsync<string>(0, ct).ConfigureAwait(false));
        }

        return new Delta(this, indexes);
    }

    public IEnumerable<DbObjectName> AllNames()
    {
        yield return Identifier;
    }

    // The indexes are kept here and not on the schema object, which every database of the store shares
    private class Delta(HStoreTagIndexFastUpdate parent, IReadOnlyList<string> indexes): ISchemaObjectDelta
    {
        public ISchemaObject SchemaObject => parent;

        public SchemaPatchDifference Difference =>
            indexes.Count > 0 ? SchemaPatchDifference.Update : SchemaPatchDifference.None;

        public void WriteUpdate(Migrator rules, TextWriter writer)
        {
            foreach (var index in indexes)
            {
                writer.WriteLine($"ALTER INDEX {index} SET ({Parameter} = off);");

                // Turning it off leaves the entries that are already pending where they are, to be scanned by every
                // read until the next vacuum
                writer.WriteLine($"SELECT gin_clean_pending_list('{index.Replace("'", "''")}'::regclass);");
            }
        }

        public void WriteRollback(Migrator rules, TextWriter writer)
        {
            foreach (var index in indexes) writer.WriteLine($"ALTER INDEX {index} RESET ({Parameter});");
        }

        public void WriteRestorationOfPreviousState(Migrator rules, TextWriter writer) => WriteRollback(rules, writer);
    }
}
