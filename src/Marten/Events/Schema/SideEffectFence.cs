#nullable enable
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Weasel.Core;
using Weasel.Postgresql;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace Marten.Events.Schema;

/// <summary>
/// marten#6420: a check on <see cref="EventProgressionTable" /> that stops a node with an older version of Marten once
/// the side effects of a shard were handed over (<see cref="SideEffectRight" />).
/// </summary>
/// <remarks>
/// Such a node updates <c>last_seq_id</c> without looking at the epoch, because it doesn't know that there is one, and
/// would perform side effects that another version performs too. It doesn't know <c>side_effect_position</c> either, so
/// the two are no longer the same after its update, and its transaction fails with everything in it. The table has only
/// rows without an epoch when the check is added, so nothing has to be validated.
/// </remarks>
internal class SideEffectFence: ISchemaObject
{
    public const string Name = "ck_mt_event_progression_side_effects";
    private readonly DbObjectName _table;

    public SideEffectFence(EventGraph events)
    {
        _table = events.ProgressionTable;
        Identifier = new PostgresqlObjectName(_table.Schema, Name, SchemaUtils.IdentifierUsage.General);
    }

    public DbObjectName Identifier { get; }

    public void WriteCreateStatement(Migrator migrator, TextWriter writer)
    {
        WriteDropStatement(migrator, writer);
        writer.WriteLine(
            $"ALTER TABLE {_table} ADD CONSTRAINT {Name} CHECK (side_effect_epoch IS NULL OR side_effect_position IS NOT DISTINCT FROM last_seq_id) NOT VALID;");
        writer.WriteLine();
    }

    public void WriteDropStatement(Migrator rules, TextWriter writer)
        => writer.WriteLine($"ALTER TABLE {_table} DROP CONSTRAINT IF EXISTS {Name};");

    public void ConfigureQueryCommand(DbCommandBuilder builder)
    {
        builder.Append(
            "SELECT 1 FROM pg_constraint k JOIN pg_class c ON k.conrelid = c.oid JOIN pg_namespace n ON c.relnamespace = n.oid WHERE n.nspname = ");
        builder.AppendParameter(_table.Schema);
        builder.Append(" AND c.relname = ");
        builder.AppendParameter(_table.Name);
        builder.Append(" AND k.conname = ");
        builder.AppendParameter(Name);
        builder.Append(";");
    }

    public async Task<ISchemaObjectDelta> CreateDeltaAsync(DbDataReader reader, CancellationToken ct = default)
        => new SchemaObjectDelta(this,
            await reader.ReadAsync(ct).ConfigureAwait(false) ? SchemaPatchDifference.None : SchemaPatchDifference.Create);

    public IEnumerable<DbObjectName> AllNames()
    {
        yield return Identifier;
    }
}
