#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events.Archiving;
using Marten.Events.Daemon.Internals;
using Marten.Internal;
using Marten.Internal.Operations;
using Marten.Storage;
using NpgsqlTypes;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     Rebuilds the table of a flat table projection from the stored events in SQL, without reading an event into
///     the application (#6521).
/// </summary>
/// <remarks>
///     <para>
///         The events are read in ranges of the event sequence. Each range is grouped by the row the events
///         write, and written by up to three statements that run one after another in the transaction that also
///         moves the projection's progress:
///     </para>
///     <list type="number">
///         <item>a <c>DELETE</c> of the rows an event of the range deletes;</item>
///         <item>an <c>UPDATE</c> of the rows that are there, with what the events of the range do to them;</item>
///         <item>an <c>INSERT ... SELECT</c> of the rows that are not there, with what the events of the range
///         make of a new row. A row the <c>UPDATE</c> already wrote is left alone.</item>
///     </list>
///     <para>
///         A row may have events in several ranges, so the second and third statement differ: what a range does
///         to a row depends on whether the row was there. That is what an event that only updates (#4255) and a
///         <c>Decrement(column)</c> on a new row need.
///     </para>
///     <para>
///         Within one row and one range the events fold as they do one after another. A column takes the value
///         of the last event that sets it, plus what later events add. For a new row, only the events from the
///         first one that maps every column count.
///     </para>
/// </remarks>
internal sealed class FlatTableSqlRebuild
{
    private readonly List<object[]> _statements = new();
    private readonly ISqlFragment[] _filters;

    private FlatTableSqlRebuild(ISqlFragment[] filters)
    {
        _filters = filters;
    }

    /// <summary>
    ///     What the SQL rebuild reads from each event, to compare a sample of it with the deserialized events before
    ///     the rebuild starts
    /// </summary>
    public List<ReadValue> ReadValues { get; } = new();

    /// <summary>
    ///     The statement that reads <see cref="ReadValues" /> for the events whose sequence is in its one parameter
    /// </summary>
    public string ProbeSql { get; private set; } = string.Empty;

    internal sealed record ReadValue(Type EventType, string Description, IParameterSetter<IEvent> Setter);

    private sealed class Floor;

    private sealed class Ceiling;

    private sealed class Filters;

    private static readonly Floor TheFloor = new();
    private static readonly Ceiling TheCeiling = new();
    private static readonly Filters TheFilters = new();

    /// <summary>
    ///     The statements for one range, with <c>:floor</c> and <c>:ceiling</c> where the range goes and
    ///     <c>:filters</c> where the projection's event filters go. For diagnostics and tests.
    /// </summary>
    public IReadOnlyList<string> Statements => _statements.Select(parts => parts.Select(x => x switch
    {
        string text => text,
        Floor => ":floor",
        Ceiling => ":ceiling",
        _ => ":filters"
    }).Join("")).ToList();

    public void Queue(IDocumentOperations operations, long floor, long ceiling)
    {
        foreach (var statement in _statements)
        {
            operations.QueueOperation(new Operation(statement, _filters, floor, ceiling));
        }
    }

    /// <summary>
    ///     Write each statement, as it is run for a range, to a command builder of its own
    /// </summary>
    public IEnumerable<CommandBuilder> BuildCommands(long floor, long ceiling)
    {
        foreach (var statement in _statements)
        {
            var builder = new CommandBuilder();
            write(builder, statement, _filters, floor, ceiling);
            yield return builder;
        }
    }

    private static void write(ICommandBuilder builder, object[] parts, ISqlFragment[] filters, long floor,
        long ceiling)
    {
        foreach (var part in parts)
        {
            switch (part)
            {
                case string text:
                    builder.Append(text);
                    break;

                case Floor:
                    builder.AppendParameter(floor, NpgsqlDbType.Bigint);
                    break;

                case Ceiling:
                    builder.AppendParameter(ceiling, NpgsqlDbType.Bigint);
                    break;

                default:
                    foreach (var filter in filters)
                    {
                        builder.Append(" and ");
                        filter.Apply(builder);
                    }

                    break;
            }
        }
    }

    private sealed class Operation: IStorageOperation, Weasel.Storage.NoDataReturnedCall
    {
        private readonly object[] _parts;
        private readonly ISqlFragment[] _filters;
        private readonly long _floor;
        private readonly long _ceiling;

        public Operation(object[] parts, ISqlFragment[] filters, long floor, long ceiling)
        {
            _parts = parts;
            _filters = filters;
            _floor = floor;
            _ceiling = ceiling;
        }

        public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
        {
            write(builder, _parts, _filters, _floor, _ceiling);
        }

        public Type DocumentType => typeof(StorageFeatures);

        public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
        {
            return Task.CompletedTask;
        }

        public OperationRole Role()
        {
            return OperationRole.Other;
        }
    }

    // What the event types do to one column
    private sealed class ColumnPlan
    {
        public List<(string Alias, string Sql)> Sets { get; } = new();
        public List<(string Alias, string Sql)> Adds { get; } = new();
        public List<(string Alias, string Sql)> Starts { get; } = new();
    }

    /// <summary>
    ///     Build the SQL rebuild for a compiled projection, or say why its mappings cannot be expressed set-based
    /// </summary>
    public static bool TryBuild(FlatTableProjection projection, FlatTableLayout layout,
        IReadOnlyList<IEventHandler> handlers, DocumentStore store, ShardName shardName,
        out FlatTableSqlRebuild? rebuild, out string? reason)
    {
        rebuild = null;
        var events = store.Options.EventGraph;
        var options = store.Options;

        if (!projection.UseSqlRebuild)
        {
            reason = $"{nameof(FlatTableProjection.UseSqlRebuild)} is false";
            return false;
        }

        if (layout.Table.PrimaryKeyColumns.Count != 1)
        {
            reason = "the table does not have a single column primary key";
            return false;
        }

        // A range is written row by row, not event by event
        if (FlatTableLayout.OrderMatters(layout.Table) is { } ordered)
        {
            reason = ordered;
            return false;
        }

        if (layout.Columns.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
            layout.Columns.Length)
        {
            reason = "two columns of the table differ only in the case of their names";
            return false;
        }

        var keySql = new List<(string Alias, string Sql)>();
        var deletes = new List<string>();
        var creates = new List<string>();
        var columns = layout.Columns.Select(_ => new ColumnPlan()).ToArray();
        var probes = new List<string>();
        var readValues = new List<ReadValue>();
        var aliases = new List<string>();

        foreach (var handler in handlers)
        {
            var eventType = handler.EventType;
            var mapping = events.EventMappingFor(eventType);
            var name = eventType.FullNameInCode();

            if (mapping.IsBinary)
            {
                reason = $"{name} is stored with a binary serializer";
                return false;
            }

            if (mapping.IsUpcastTarget || events.AliasesForEvents([eventType]).Any(x => x != mapping.EventTypeName))
            {
                reason = $"{name} is read from events stored under another event type name";
                return false;
            }

            if (events.AllEvents().Any(x => x.DocumentType != eventType && x.EventTypeName == mapping.EventTypeName))
            {
                reason = $"another event type is stored as '{mapping.EventTypeName}', like {name}";
                return false;
            }

            var alias = FlatTableSql.Literal(mapping.EventTypeName);
            if (aliases.Contains(alias))
            {
                reason = $"two event types of the projection are stored as '{mapping.EventTypeName}'";
                return false;
            }

            aliases.Add(alias);

            // The row's key
            string key;
            if (handler.ComputedKey != null)
            {
                reason = $"the primary key is computed from {name} ({handler.ComputedKey})";
                return false;
            }

            if (handler.KeyMembers.Length == 0)
            {
                key = "d.stream_id";
            }
            else
            {
                if (!FlatTableJson.TryRead(eventType, handler.KeyMembers, options, out key, out _, out reason))
                {
                    reason = "the primary key " + reason;
                    return false;
                }

                probes.Add($"CASE WHEN d.type = {alias} THEN {key} END");
                readValues.Add(new ReadValue(eventType,
                    $"{name}.{handler.KeyMembers.Select(x => x.Name).Join(".")}", handler.KeySetter));
            }

            keySql.Add((alias, key));

            if (handler.Kind == FlatTableEventKind.Delete)
            {
                deletes.Add(alias);
                continue;
            }

            if (handler.Kind == FlatTableEventKind.Upsert)
            {
                creates.Add(alias);
            }

            var mapped = new HashSet<int>();
            foreach (var op in handler.Ops)
            {
                if (op.ColumnIndex < 0 || !mapped.Add(op.ColumnIndex))
                {
                    reason = $"{name} maps the column {op.ColumnName} twice, or maps the primary key";
                    return false;
                }

                var column = layout.Columns[op.ColumnIndex];
                var plan = columns[op.ColumnIndex];

                if (op.Computed != null)
                {
                    reason = $"the column {op.ColumnName} is computed from {name} ({op.Computed})";
                    return false;
                }

                string value;
                var valueType = string.Empty;
                if (op.Members.Length == 0)
                {
                    // Written into the statement as the event by itself writes it, and given the column's type
                    // as an untyped value in a list has none
                    value = op.IsSet ? $"CAST({op.Literal} AS {column.Type})" : op.Literal!;
                }
                else
                {
                    if (!FlatTableJson.TryRead(eventType, op.Members, options, out value, out valueType,
                            out reason))
                    {
                        return false;
                    }

                    probes.Add($"CASE WHEN d.type = {alias} THEN {value} END");
                    readValues.Add(new ReadValue(eventType, $"{name}.{op.Members.Select(x => x.Name).Join(".")}",
                        op.Setter!));
                }

                if (op.IsSet)
                {
                    plan.Sets.Add((alias, value));
                    continue;
                }

                if (column.Class != FlatTableColumnClass.Exact)
                {
                    reason =
                        $"the column {column.Name} is added to and is a {column.Type}. Only an integer or a numeric without a scale adds up to the same value in any order";
                    return false;
                }

                if (op.Members.Length != 0)
                {
                    var whole = FlatTableJson.IsWholeNumber(valueType);
                    var columnIsWhole = FlatTableJson.IsWholeNumber(normalize(column.Type));
                    if (!whole && valueType != "numeric" || !whole && columnIsWhole)
                    {
                        reason =
                            $"the column {column.Name} is a {column.Type} and has a {valueType} added to it, which is rounded as each event is stored";
                        return false;
                    }
                }

                plan.Adds.Add((alias, op.Subtract ? $"-({value})" : value));

                if (handler.Kind == FlatTableEventKind.Upsert)
                {
                    // What the column of a new row starts at
                    plan.Starts.Add((alias,
                        op.Members.Length == 0 ? op.InsertLiteral! : op.Subtract ? $"-({value})" : value));
                }
            }
        }

        var filters = store.buildEventLoaderFilters(projection.IncludedEventTypes, projection.StreamType,
                projection.IncludeArchivedEvents, [])
            // The statements name the event types themselves
            .Where(x => x is not EventTypeFilter)
            .ToArray();

        rebuild = new FlatTableSqlRebuild(filters);
        rebuild.ReadValues.AddRange(readValues);

        var schema = events.DatabaseSchemaName;
        rebuild.ProbeSql = probes.Count == 0
            ? string.Empty
            : $"select d.seq_id, {probes.Join(", ")} from {schema}.mt_events as d where d.seq_id = ANY($1){tenantFilter(events, shardName)} order by d.seq_id";

        var source = sourceSql(store, shardName, filters, keySql, columns, aliases);

        var live = new List<object>(source);
        if (deletes.Count != 0)
        {
            live.Add(
                $", w AS (SELECT src.*, max(seq) FILTER (WHERE typ IN ({deletes.Join(", ")})) OVER (PARTITION BY k) AS last_del FROM src)");
        }

        // The events after the last one that deleted the row
        var windows = new List<string>();
        if (creates.Count != 0)
        {
            windows.Add($"min(seq) FILTER (WHERE typ IN ({creates.Join(", ")})) OVER (PARTITION BY k) AS first_full");
        }

        for (var i = 0; i < columns.Length; i++)
        {
            if (columns[i].Sets.Count != 0)
            {
                windows.Add(
                    $"max(seq) FILTER (WHERE typ IN ({columns[i].Sets.Select(x => x.Alias).Join(", ")})) OVER (PARTITION BY k) AS ls{i}");
            }
        }

        var from = deletes.Count != 0 ? "w WHERE last_del IS NULL OR seq > last_del" : "src";
        var all = deletes.Count != 0 ? "w.*" : "src.*";
        live.Add($", live AS (SELECT {all}{windows.Select(x => ", " + x).Join("")} FROM {from})");

        if (deletes.Count != 0)
        {
            var delete = new List<object>(source)
            {
                $" DELETE FROM {layout.TableReference} USING (SELECT DISTINCT k FROM src WHERE typ IN ({deletes.Join(", ")})) AS gone WHERE {layout.ExistingRow}.{layout.QuotedPrimaryKey} = gone.k"
            };

            rebuild._statements.Add(delete.ToArray());
        }

        if (columns.Any(x => x.Sets.Count != 0 || x.Adds.Count != 0))
        {
            var update = new List<object>(live) { updateSql(layout, columns) };
            rebuild._statements.Add(update.ToArray());
        }

        if (creates.Count != 0)
        {
            var insert = new List<object>(live) { insertSql(layout, columns) };
            rebuild._statements.Add(insert.ToArray());
        }

        reason = null;
        return true;
    }

    private static string normalize(string type)
    {
        return type.Trim().ToLowerInvariant() switch
        {
            "int" or "int4" => "integer",
            "int8" => "bigint",
            "int2" => "smallint",
            "decimal" => "numeric",
            var other => other
        };
    }

    private static string caseOf(List<(string Alias, string Sql)> branches)
    {
        var builder = new StringBuilder("CASE d.type");
        foreach (var (alias, sql) in branches)
        {
            builder.Append(" WHEN ").Append(alias).Append(" THEN ").Append(sql);
        }

        return builder.Append(" END").ToString();
    }

    // WITH src AS (...): one row per event of the range, with the row's key and what the event gives each column
    private static List<object> sourceSql(DocumentStore store, ShardName shardName, ISqlFragment[] filters,
        List<(string Alias, string Sql)> keys, ColumnPlan[] columns, List<string> aliases)
    {
        var events = store.Options.EventGraph;
        var schema = events.DatabaseSchemaName;

        var select = new StringBuilder("WITH src AS (SELECT ");

        // Every event type of a projection usually reads the key the same way
        select.Append(keys.Select(x => x.Sql).Distinct().Count() == 1 ? keys[0].Sql : caseOf(keys));
        select.Append(" AS k, d.seq_id AS seq, d.type AS typ");

        for (var i = 0; i < columns.Length; i++)
        {
            if (columns[i].Sets.Count != 0) select.Append($", {caseOf(columns[i].Sets)} AS s{i}");
            if (columns[i].Adds.Count != 0) select.Append($", {caseOf(columns[i].Adds)} AS a{i}");
            if (columns[i].Starts.Count != 0) select.Append($", {caseOf(columns[i].Starts)} AS n{i}");
        }

        select.Append($" FROM {schema}.mt_events AS d");

        // As the daemon's event loader joins the streams. Only a filter on the stream type reads them.
        if (filters.OfType<AggregateTypeFilter>().Any())
        {
            select.Append($" INNER JOIN {schema}.mt_streams AS s ON d.stream_id = s.id");
            if (events.TenancyStyle == TenancyStyle.Conjoined)
            {
                select.Append(" AND d.tenant_id = s.tenant_id");
            }
        }

        select.Append(" WHERE d.seq_id > ");

        var parts = new List<object> { select.ToString(), TheFloor, " AND d.seq_id <= ", TheCeiling };

        parts.Add($"{tenantFilter(events, shardName)} AND d.type IN ({aliases.Join(", ")})");
        parts.Add(TheFilters);
        parts.Add(")");

        return parts;
    }

    // As the daemon's event loader does for a shard of one tenant (#4596). Every tenant numbers its events from 1
    // there, so a sequence alone does not name an event.
    private static string tenantFilter(EventGraph events, ShardName shardName)
    {
        return shardName.TenantId != null && events.UseTenantPartitionedEvents
            ? $" AND d.tenant_id = {FlatTableSql.Literal(shardName.TenantId)}"
            : string.Empty;
    }

    private static string adds(ColumnPlan plan, int i, string after)
    {
        return $"typ IN ({plan.Adds.Select(x => x.Alias).Join(", ")}) AND {after}";
    }

    // start + what was added, as adding one after another gives it: NULL once a NULL was added
    private static string plus(string start, int i)
    {
        return $"CASE WHEN agg.ac{i} = 0 THEN {start} WHEN agg.an{i} THEN NULL ELSE {start} + agg.av{i} END";
    }

    private static string updateSql(FlatTableLayout layout, ColumnPlan[] columns)
    {
        var aggregates = new List<string>();
        var assignments = new List<string>();

        for (var i = 0; i < columns.Length; i++)
        {
            var plan = columns[i];
            var column = layout.Columns[i];
            var existing = $"{layout.ExistingRow}.{column.Quoted}";

            if (plan.Sets.Count == 0 && plan.Adds.Count == 0) continue;

            if (plan.Sets.Count != 0)
            {
                aggregates.Add($"max(ls{i}) AS ls{i}");
                aggregates.Add($"(array_agg(s{i}) FILTER (WHERE seq = ls{i}))[1] AS sv{i}");
            }

            if (plan.Adds.Count != 0)
            {
                // What was added after the last event that set the column
                var filter = adds(plan, i, plan.Sets.Count != 0 ? $"(ls{i} IS NULL OR seq > ls{i})" : "true");
                aggregates.Add($"sum(a{i}) FILTER (WHERE {filter}) AS av{i}");
                aggregates.Add($"coalesce(bool_or(a{i} IS NULL) FILTER (WHERE {filter}), false) AS an{i}");
                aggregates.Add($"count(*) FILTER (WHERE {filter}) AS ac{i}");
            }

            if (plan.Adds.Count == 0)
            {
                assignments.Add(
                    $"{column.Quoted} = CASE WHEN agg.ls{i} IS NOT NULL THEN agg.sv{i} ELSE {existing} END");
            }
            else if (plan.Sets.Count == 0)
            {
                assignments.Add($"{column.Quoted} = {plus(existing, i)}");
            }
            else
            {
                assignments.Add(
                    $"{column.Quoted} = CASE WHEN agg.ls{i} IS NOT NULL THEN {plus($"CAST(agg.sv{i} AS {column.Type})", i)} ELSE {plus(existing, i)} END");
            }
        }

        return
            $" UPDATE {layout.TableReference} SET {assignments.Join(", ")} FROM (SELECT k, {aggregates.Join(", ")} FROM live GROUP BY k) AS agg WHERE {layout.ExistingRow}.{layout.QuotedPrimaryKey} = agg.k";
    }

    private static string insertSql(FlatTableLayout layout, ColumnPlan[] columns)
    {
        var aggregates = new List<string>();
        var values = new List<string>();

        for (var i = 0; i < columns.Length; i++)
        {
            var plan = columns[i];
            var column = layout.Columns[i];

            if (plan.Sets.Count != 0)
            {
                aggregates.Add($"(array_agg(s{i}) FILTER (WHERE seq = ls{i}))[1] AS sv{i}");
            }

            if (plan.Adds.Count == 0)
            {
                // The event that creates the row sets the column, or a later one does
                values.Add($"agg.sv{i}");
                continue;
            }

            // The column starts at what the event that creates the row gives it, or at what a later event sets it to
            string after;
            string start;
            if (plan.Sets.Count != 0)
            {
                aggregates.Add($"coalesce(bool_or(ls{i} >= first_full), false) AS hs{i}");
                after = $"seq > CASE WHEN ls{i} >= first_full THEN ls{i} ELSE first_full END";

                start = plan.Starts.Count != 0
                    ? $"CASE WHEN agg.hs{i} THEN CAST(agg.sv{i} AS {column.Type}) ELSE CAST(agg.nv{i} AS {column.Type}) END"
                    : $"CAST(agg.sv{i} AS {column.Type})";
            }
            else
            {
                after = "seq > first_full";
                start = $"CAST(agg.nv{i} AS {column.Type})";
            }

            if (plan.Starts.Count != 0)
            {
                aggregates.Add($"(array_agg(n{i}) FILTER (WHERE seq = first_full))[1] AS nv{i}");
            }

            var filter = adds(plan, i, after);
            aggregates.Add($"sum(a{i}) FILTER (WHERE {filter}) AS av{i}");
            aggregates.Add($"coalesce(bool_or(a{i} IS NULL) FILTER (WHERE {filter}), false) AS an{i}");
            aggregates.Add($"count(*) FILTER (WHERE {filter}) AS ac{i}");

            values.Add(plus(start, i));
        }

        var names = layout.Columns.Select(x => x.Quoted).Prepend(layout.QuotedPrimaryKey).Join(", ");

        return
            $" INSERT INTO {layout.TableReference} ({names}) SELECT agg.k{values.Select(x => ", " + x).Join("")} FROM (SELECT k{aggregates.Select(x => ", " + x).Join("")} FROM live WHERE first_full IS NOT NULL AND seq >= first_full GROUP BY k) AS agg ON CONFLICT ON CONSTRAINT {layout.QuotedPrimaryKeyName} DO NOTHING";
    }
}
