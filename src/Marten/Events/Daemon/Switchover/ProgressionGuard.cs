#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Schema;
using Npgsql;
using Weasel.Core;
using Weasel.Postgresql;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     marten#6519: the trigger on <c>mt_event_progression</c> that refuses to move the position of a projection that was
///     switched to another table, unless the writer knows of the switch.
/// </summary>
/// <remarks>
///     <para>
///         The switch happens with the copy at exactly the position of the live shard, so the position is the same before
///         and after. A node that missed the pause passes the check on the position, and would write what its old code
///         made into the new table. What tells the two apart is the generation in <see cref="ProjectionGenerationsTable" />,
///         which every switch raises.
///     </para>
///     <para>
///         It is a trigger, and not a condition in Marten's own statement, because the statement of a node on an older
///         version can't be changed. While the generation is 0 the trigger lets everybody through, so a rolling
///         deployment is not disturbed before the first switch.
///     </para>
///     <para>
///         Somebody who goes back to such a version after a switch removes the protection, see
///         <see cref="ProjectionCopyStorage.RemoveProtectionAsync" />. The trigger and the numbers stay, so that the schema has
///         no difference and no later switch reuses a number. The next switch protects its projection again.
///     </para>
///     <para>
///         The function reads the generation after PostgreSQL has given it the lock on the progression row, with a
///         snapshot of its own. A batch that waited for the switch therefore sees it. A first commit has no row to wait
///         for, so there the function locks the generation instead.
///     </para>
/// </remarks>
internal class ProgressionGuard: ISchemaObject
{
    public const string TriggerName = "mt_guard_projection_progress";
    public const string FunctionName = "mt_guard_projection_progress";

    /// <summary>The setting in which a writer names what it knows, as shard identity, bar, generation.</summary>
    public const string Setting = "marten.switch_generation";

    /// <summary>The value for a write that isn't a shard's batch: a rewind, a reset, a rebuild that somebody asked for.</summary>
    public const string Anyone = "*";

    public const string SqlState = "MT010";

    private readonly string _schema;
    private readonly DbObjectName _table;

    public ProgressionGuard(string schemaName)
    {
        _schema = schemaName;
        _table = new PostgresqlObjectName(schemaName, EventProgressionTable.Name);
        Identifier = new PostgresqlObjectName(schemaName, FunctionName, SchemaUtils.IdentifierUsage.Function);
    }

    public DbObjectName Identifier { get; }

    /// <summary>Said before a batch moves a shard's position. No rows come back, so it doesn't shift a page's answers.</summary>
    public static string NameGeneration(string shardIdentity, long generation)
        => $"set local {Setting} = {Sql.Literal($"{shardIdentity}|{generation}")}";

    /// <summary>Said before a write to the progression that is meant to happen whatever was switched.</summary>
    public static string NameAnyone() => $"set local {Setting} = '{Anyone}'";

    /// <summary>
    ///     As <see cref="NameAnyone()" /> for commands whose rows nobody reads. It also works where the transaction is the
    ///     one PostgreSQL opens around a batch by itself, which <c>set local</c> warns about.
    /// </summary>
    public static string SelectAnyone() => $"select pg_catalog.set_config('{Setting}', '{Anyone}', true)";

    /// <summary>
    ///     Names the generation ahead of a batch's write to the progression, in a statement of its own. Always said by a
    ///     store that has the guard, 0 included, so that nothing an earlier statement of the transaction named is left.
    /// </summary>
    public static void NameGeneration(ICommandBuilder builder, EventGraph events, ShardName shard, long generation)
    {
        if (!events.Options.Projections.EnableSwitchover) return;

        builder.Append(NameGeneration(shard.Identity, generation));
        builder.StartNewCommand();
    }

    /// <summary>As <see cref="NameAnyone()" />, for an operation. Never for one that rides in a shard's batch.</summary>
    public static void NameAnyone(ICommandBuilder builder, EventGraph events)
    {
        if (!events.Options.Projections.EnableSwitchover) return;

        builder.Append(NameAnyone());
        builder.StartNewCommand();
    }

    /// <summary>To the daemon a refused batch is one whose shard has moved on, as when the position moved.</summary>
    public static bool TryTransform(Exception original, EventRange range, [NotNullWhen(true)] out Exception? transformed)
    {
        if (original is PostgresException { SqlState: SqlState })
        {
            transformed = new ProgressionProgressOutOfOrderException(range.ShardName);
            return true;
        }

        transformed = null;
        return false;
    }

    private string body() => $"""

        declare
            shard text;
            part text;
            projection text;
            projection_version integer;
            stored bigint;
            named text;
        begin
            if tg_op = 'UPDATE' then
                if new.last_seq_id is not distinct from old.last_seq_id and new.name = old.name then
                    return new;
                end if;
                shard := new.name;
            elsif tg_op = 'INSERT' then
                -- A row at 0 holds no progress. And for an insert that meets an existing row, the update decides
                if coalesce(new.last_seq_id, 0) = 0
                    or exists (select 1 from {Sql.Name(_schema, EventProgressionTable.Name)} p where p.name = new.name) then
                    return new;
                end if;
                shard := new.name;
            else
                if coalesce(old.last_seq_id, 0) = 0 then
                    return old;
                end if;
                shard := old.name;
            end if;

            projection := split_part(shard, ':', 1);
            part := split_part(shard, ':', 2);
            projection_version := case when part ~ '^V[0-9]+$' then substr(part, 2)::integer else 1 end;

            if tg_op = 'INSERT' then
                select g.generation into stored from {Sql.Name(_schema, ProjectionGenerationsTable.Name)} g
                    where g.projection_name = projection and g.version = projection_version and g.guarded for share;
            else
                select g.generation into stored from {Sql.Name(_schema, ProjectionGenerationsTable.Name)} g
                    where g.projection_name = projection and g.version = projection_version and g.guarded;
            end if;

            if coalesce(stored, 0) > 0 then
                named := current_setting('{Setting}', true);
                -- The one who names it may know of more switches than this row had: the members of a composite share a number
                if named is null or (named <> '{Anyone}'
                    and (left(named, length(shard) + 1) <> shard || '|' or substr(named, length(shard) + 2)::bigint < stored)) then
                    raise exception 'Marten: the documents of projection % were switched to another table, and this process does not know that. Its write to the progress of % was refused.', projection, shard
                        using errcode = '{SqlState}',
                        hint = 'Every process that runs this projection needs Marten 10.8 or later with opts.Projections.EnableSwitchover turned on.';
                end if;
            end if;

            if tg_op = 'DELETE' then
                return old;
            end if;
            return new;
        end;

        """.Replace("\r\n", "\n");

    public void WriteCreateStatement(Migrator migrator, TextWriter writer)
    {
        writer.WriteLine($"create or replace function {Sql.Name(_schema, FunctionName)}() returns trigger language plpgsql as $guard${body()}$guard$;");
        writer.WriteLine($"drop trigger if exists {TriggerName} on {Sql.Name(_schema, _table.Name)};");
        writer.WriteLine($"create trigger {TriggerName} before insert or delete or update of last_seq_id, name on {Sql.Name(_schema, _table.Name)} for each row execute function {Sql.Name(_schema, FunctionName)}();");
    }

    public void WriteDropStatement(Migrator rules, TextWriter writer)
    {
        writer.WriteLine($"drop trigger if exists {TriggerName} on {Sql.Name(_schema, _table.Name)};");
        writer.WriteLine($"drop function if exists {Sql.Name(_schema, FunctionName)}();");
    }

    // One row when the trigger is there, enabled for ordinary sessions, and runs this version of the function
    private const string ExistsSql =
        "select 1 from pg_catalog.pg_trigger t join pg_catalog.pg_class c on c.oid = t.tgrelid join pg_catalog.pg_namespace n on n.oid = c.relnamespace " +
        "join pg_catalog.pg_proc p on p.oid = t.tgfoid where not t.tgisinternal and t.tgenabled in ('O', 'A')";

    public void ConfigureQueryCommand(DbCommandBuilder builder)
    {
        builder.Append(ExistsSql + " and t.tgname = ");
        builder.AppendParameter(TriggerName);
        builder.Append(" and c.relname = ");
        builder.AppendParameter(_table.Name);
        builder.Append(" and n.nspname = ");
        builder.AppendParameter(_schema);
        builder.Append(" and p.prosrc = ");
        builder.AppendParameter(body());
        builder.Append(";");
    }

    public async Task<ISchemaObjectDelta> CreateDeltaAsync(DbDataReader reader, CancellationToken ct = default)
    {
        var exists = await reader.ReadAsync(ct).ConfigureAwait(false);
        return new SchemaObjectDelta(this, exists ? SchemaPatchDifference.None : SchemaPatchDifference.Create);
    }

    /// <summary>
    ///     Is the trigger in place? A switch asks, because a table that something else rebuilt or restored can come back
    ///     without its trigger, and nobody is told.
    /// </summary>
    public async Task<bool> IsInPlaceAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            ExistsSql + " and t.tgname = $1 and c.relname = $2 and n.nspname = $3 and p.prosrc = $4", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = TriggerName });
        command.Parameters.Add(new NpgsqlParameter { Value = _table.Name });
        command.Parameters.Add(new NpgsqlParameter { Value = _schema });
        command.Parameters.Add(new NpgsqlParameter { Value = body() });
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) != null;
    }

    public IEnumerable<DbObjectName> AllNames()
    {
        yield return Identifier;
    }
}
