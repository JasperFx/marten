#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;
using Marten.Events;
using Marten.Events.Schema;
using Npgsql;
using NpgsqlTypes;

namespace Marten.Storage;

public partial class MartenDatabase
{
    /// <summary>
    /// jasperfx#1317: one tag type's values, a page at a time, each with how many non-archived events carry it and
    /// the first and last of their sequences.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>TagTables mode</b> reads the tag type's own table, <c>mt_event_tag_{suffix}</c>, whose primary key starts
    /// with <c>value</c>, so a page is a range of that index in its native order (uuid, integer or text), joined to
    /// <c>mt_events</c> to leave archived events out. <b>HStore mode</b> reads the value under the tag's key in
    /// <c>mt_events.tags</c>, ordered as text with the "C" collation; the GIN index there finds the tagged events but
    /// can't be range-scanned, so a page reads every event carrying the tag.
    /// </para>
    /// <para>
    /// A tenant narrows the listing under conjoined tenancy and per-tenant partitioning, and is ignored otherwise,
    /// the same rule as <see cref="CountEventsInRangesAsync" />.
    /// </para>
    /// </remarks>
    public async Task<TagValuePage> FetchTagValuesAsync(TagValueQuery query, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.AssertIsWellFormed();

        var events = Options.EventGraph;
        var registration = events.TagTypes.RequireByTagName(query.TagName, nameof(query));

        var conjoined = events.TenancyStyle == TenancyStyle.Conjoined;
        var tenantId = conjoined || events.UseTenantPartitionedEvents ? query.TenantId : null;

        var command = events.DcbStorageMode == DcbStorageMode.HStore
            ? hstoreTagValuesCommand(events, registration, query, tenantId)
            : tagTableValuesCommand(events, registration, query, tenantId, conjoined);

        var values = new List<TagValueSummary>(Math.Min(query.PageSize, 1000) + 1);

        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);
            command.Connection = conn;

            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                values.Add(new TagValueSummary(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2),
                    reader.GetInt64(3)));
            }
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            // No event storage means no tagged events
            logMissingEventStorage(e, nameof(FetchTagValuesAsync));
            return TagValuePage.Empty;
        }
        finally
        {
            await command.DisposeAsync().ConfigureAwait(false);
            await conn.CloseAsync().ConfigureAwait(false);
        }

        // One more row than the page was read, so a full last page isn't followed by an empty one
        if (values.Count <= query.PageSize)
        {
            return new TagValuePage(values, null);
        }

        values.RemoveAt(values.Count - 1);
        return new TagValuePage(values, values[^1].Value);
    }

    private static NpgsqlCommand tagTableValuesCommand(EventGraph events, ITagTypeRegistration registration,
        TagValueQuery query, string? tenantId, bool conjoined)
    {
        var schema = events.DatabaseSchemaName;
        var command = new NpgsqlCommand();
        var sql = new StringBuilder();

        // #6341: a date renders as TagValueCodec's yyyy-MM-dd, whatever the session's DateStyle
        var valueText = EventTagTable.ValueAsText("t.value", registration.SimpleType);
        sql.Append("select ").Append(valueText).Append(", count(*), min(t.seq_id), max(t.seq_id) from ");
        sql.Append(schema).Append(".mt_event_tag_").Append(registration.TableSuffix).Append(" t join ");
        sql.Append(schema).Append(".mt_events e on e.seq_id = t.seq_id");

        // Under per-tenant partitioning a sequence is only unique within its tenant
        if (conjoined) sql.Append(" and e.tenant_id = t.tenant_id");

        sql.Append(" where e.is_archived = false");

        if (tenantId != null)
        {
            sql.Append(conjoined ? " and t.tenant_id = " : " and e.tenant_id = ");
            sql.Append(parameter(command, tenantId, NpgsqlDbType.Varchar));
        }

        if (query.After != null)
        {
            // Keyset by the stored value in its own type, so the page is a range of the tag table's primary key
            sql.Append(" and t.value > ");
            sql.Append(parameter(command, query.After, NpgsqlDbType.Text));
            sql.Append("::").Append(postgresqlTypeFor(registration.SimpleType));
        }

        appendPrefix(sql, command, valueText, query.Prefix);

        sql.Append(" group by t.value order by t.value limit ");
        sql.Append(parameter(command, query.PageSize + 1, NpgsqlDbType.Integer));

        command.CommandText = sql.ToString();
        return command;
    }

    private static NpgsqlCommand hstoreTagValuesCommand(EventGraph events, ITagTypeRegistration registration,
        TagValueQuery query, string? tenantId)
    {
        var command = new NpgsqlCommand();
        var sql = new StringBuilder();
        var key = parameter(command, registration.TableSuffix, NpgsqlDbType.Text);

        // COLLATE binds tighter than ->, so the lookup is parenthesized
        var value = $"(e.tags -> {key}) collate \"C\"";
        sql.Append("select ").Append(value).Append(" as value, count(*), min(e.seq_id), max(e.seq_id) from ");
        sql.Append(events.DatabaseSchemaName).Append(".mt_events e where e.tags ? ").Append(key);
        sql.Append(" and e.is_archived = false");

        if (tenantId != null)
        {
            sql.Append(" and e.tenant_id = ");
            sql.Append(parameter(command, tenantId, NpgsqlDbType.Varchar));
        }

        if (query.After != null)
        {
            sql.Append(" and ").Append(value).Append(" > ");
            sql.Append(parameter(command, query.After, NpgsqlDbType.Text));
        }

        appendPrefix(sql, command, $"(e.tags -> {key})", query.Prefix);

        sql.Append(" group by 1 order by 1 limit ");
        sql.Append(parameter(command, query.PageSize + 1, NpgsqlDbType.Integer));

        command.CommandText = sql.ToString();
        return command;
    }

    private static void appendPrefix(StringBuilder sql, NpgsqlCommand command, string valueText, string? prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return;

        // Ordinal case-insensitive, as EventQuery.TagValues compares values; starts_with needs no LIKE escaping
        sql.Append(" and starts_with(lower(").Append(valueText).Append("), lower(");
        sql.Append(parameter(command, prefix, NpgsqlDbType.Text));
        sql.Append("))");
    }

    private static string parameter(NpgsqlCommand command, object value, NpgsqlDbType type)
    {
        command.Parameters.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = type });
        return "$" + command.Parameters.Count;
    }

    private static string postgresqlTypeFor(Type simpleType)
    {
        if (simpleType == typeof(Guid)) return "uuid";
        if (simpleType == typeof(int)) return "integer";
        if (simpleType == typeof(long)) return "bigint";
        if (simpleType == typeof(short)) return "smallint";

        // #6341: the After key is the yyyy-MM-dd this listing returned, which ::date reads under every DateStyle
        if (simpleType == typeof(DateOnly)) return "date";
        return "text";
    }
}
