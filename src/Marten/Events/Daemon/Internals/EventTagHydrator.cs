#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;
using Marten.Events.Schema;
using Marten.Internal.Sessions;
using Npgsql;
using NpgsqlTypes;

namespace Marten.Events.Daemon.Internals;

/// <summary>
/// marten#6003: reads the stored DCB tags of events the daemon loaded, for a projection that groups by them
/// (<c>IdentityFromTag&lt;TTag&gt;()</c>, which sets <c>EventFilterable.IncludeEventTags</c>). Tags are written at
/// append and never read back by the daemon otherwise, so without this an async tag-grouped projection groups nothing.
/// </summary>
/// <remarks>
/// One extra query per page, by the page's sequences: the <c>tags</c> column in HStore mode, or one statement probing
/// every registered tag table through its <c>seq_id</c> index. Also the read behind <c>EventQuery.IncludeTags</c> and
/// <c>QueryByTagsAsync(query, includeTags: true)</c> (marten#6210). Under conjoined tenancy a row matches its event by sequence
/// and tenant, because under per-tenant event partitioning a sequence is only unique within its tenant.
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2067",
    Justification = "Tag types are registered with RegisterTagType, which preserves them per the AOT publishing guide.")]
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "Tag types are registered with RegisterTagType, which preserves them per the AOT publishing guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "Tag types are registered with RegisterTagType, which preserves them per the AOT publishing guide.")]
internal static class EventTagHydrator
{
    private static readonly ConcurrentDictionary<Type, Func<object, object>> _wrappers = new();

    public static Task HydrateAsync(EventGraph events, QuerySession session, IReadOnlyList<IEvent> loaded,
        CancellationToken token)
        => HydrateAsync(events, session, loaded, replace: false, token);

    /// <summary>
    /// marten#6210 / jasperfx#1318: the same read for <c>EventQuery.IncludeTags</c> and
    /// <c>QueryByTagsAsync(query, includeTags: true)</c>. With <paramref name="replace"/>, every event's tags are set to
    /// exactly what is stored, and an event that carries none gets an empty list, never null: null means "not read".
    /// </summary>
    public static async Task HydrateAsync(EventGraph events, QuerySession session, IReadOnlyList<IEvent> loaded,
        bool replace, CancellationToken token)
    {
        if (loaded.Count == 0) return;

        if (events.TagTypes.Count == 0)
        {
            if (replace)
            {
                foreach (var @event in loaded) @event.ReplaceTags([]);
            }

            return;
        }

        // With replace, the stored tags are collected first and then set, so a tag the event already carried in
        // memory (one a filter selected it by, or one from an earlier read) is not kept twice or kept stale
        Dictionary<IEvent, List<EventTag>>? collected = replace
            ? new Dictionary<IEvent, List<EventTag>>(loaded.Count, ReferenceEqualityComparer.Instance)
            : null;

        await readTagsAsync(events, session, loaded, collected, token).ConfigureAwait(false);

        if (collected == null) return;

        foreach (var @event in loaded)
        {
            @event.ReplaceTags(collected.TryGetValue(@event, out var tags) ? tags : []);
        }
    }

    private static async Task readTagsAsync(EventGraph events, QuerySession session, IReadOnlyList<IEvent> loaded,
        Dictionary<IEvent, List<EventTag>>? collected, CancellationToken token)
    {

        var conjoined = events.TenancyStyle == TenancyStyle.Conjoined;
        var bySequence = new Dictionary<(long, string?), IEvent>(loaded.Count);
        foreach (var @event in loaded)
        {
            bySequence[(@event.Sequence, conjoined ? @event.TenantId : null)] = @event;
        }

        var sequences = loaded.Select(x => x.Sequence).Distinct().ToArray();
        var schema = events.DatabaseSchemaName;

        if (events.DcbStorageMode == DcbStorageMode.HStore)
        {
            var command = new NpgsqlCommand(
                $"select seq_id, tenant_id, tags from {schema}.mt_events where seq_id = any(:seqs) and tags is not null");
            command.Parameters.AddWithValue("seqs", NpgsqlDbType.Array | NpgsqlDbType.Bigint, sequences);

            await using var reader = await session.ExecuteReaderAsync(command, token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var sequence = reader.GetInt64(0);
                var tenantId = conjoined ? reader.GetString(1) : null;
                if (!bySequence.TryGetValue((sequence, tenantId), out var @event)) continue;

                var tags = await reader.GetFieldValueAsync<Dictionary<string, string?>>(2, token)
                    .ConfigureAwait(false);
                foreach (var (suffix, text) in tags)
                {
                    if (text == null) continue;

                    var registration = events.TagTypes.FirstOrDefault(x => x.TableSuffix == suffix);
                    if (registration == null) continue;

                    addTag(@event, registration, parse(text, registration.SimpleType), collected);
                }
            }

            return;
        }

        // marten#6210: one statement for every tag table, so a page costs one extra round trip whatever the
        // number of registered tag types. Each probe is the tag table's seq_id index; the value comes back as text,
        // the form the HStore path above already parses, and the ordinal says which tag type it belongs to.
        var registrations = events.TagTypes.ToArray();
        var sql = new StringBuilder();
        for (var i = 0; i < registrations.Length; i++)
        {
            if (i > 0) sql.Append(" union all ");
            sql.Append("select seq_id, ");
            sql.Append(conjoined ? "tenant_id" : "null::text");
            sql.Append(", ");
            sql.Append(i.ToString(CultureInfo.InvariantCulture));
            sql.Append(", ");

            // #6341: a date comes back as TagValueCodec's yyyy-MM-dd, whatever the session's DateStyle
            sql.Append(EventTagTable.ValueAsText("value", registrations[i].SimpleType));
            sql.Append(" from ");
            sql.Append(schema);
            sql.Append(".mt_event_tag_");
            sql.Append(registrations[i].TableSuffix);
            sql.Append(" where seq_id = any(:seqs)");
        }

        var probe = new NpgsqlCommand(sql.ToString());
        probe.Parameters.AddWithValue("seqs", NpgsqlDbType.Array | NpgsqlDbType.Bigint, sequences);

        await using var rows = await session.ExecuteReaderAsync(probe, token).ConfigureAwait(false);
        while (await rows.ReadAsync(token).ConfigureAwait(false))
        {
            var sequence = rows.GetInt64(0);
            var tenantId = conjoined ? rows.GetString(1) : null;
            if (!bySequence.TryGetValue((sequence, tenantId), out var @event)) continue;

            var registration = registrations[rows.GetInt32(2)];
            addTag(@event, registration, parse(rows.GetString(3), registration.SimpleType), collected);
        }
    }

    private static void addTag(IEvent @event, ITagTypeRegistration registration, object value,
        Dictionary<IEvent, List<EventTag>>? collected)
    {
        var tag = wrap(registration, value);

        if (collected != null)
        {
            if (!collected.TryGetValue(@event, out var list))
            {
                list = new List<EventTag>();
                collected[@event] = list;
            }

            var eventTag = new EventTag(registration.TagType, tag);
            if (!list.Contains(eventTag)) list.Add(eventTag);
            return;
        }

        if (@event.Tags != null)
        {
            foreach (var existing in @event.Tags)
            {
                if (existing.TagType == registration.TagType && Equals(existing.Value, tag)) return;
            }
        }

        @event.AddTag(new EventTag(registration.TagType, tag));
    }

    // The stored simple value as the registered tag type
    private static object wrap(ITagTypeRegistration registration, object value)
    {
        if (registration.TagType == registration.SimpleType) return value;

        var wrapper = _wrappers.GetOrAdd(registration.TagType, tagType =>
        {
            if (TagValueCodec.TryResolveWrapper(tagType, out var info))
            {
                return raw => StrongTypedIdResolver.Wrap(info, raw);
            }

            throw new InvalidOperationException(
                $"Marten can't build a {tagType.FullNameInCode()} tag from its stored value. A tag type read back for IdentityFromTag has to wrap a single {string.Join(", ", TagValueCodec.SupportedValueTypes.Select(x => x.Name))} value.");
        });

        return wrapper(value);
    }

    // #6341: the shared codec, which reads back exactly what TagValueCodec.Format (and ValueAsText) wrote
    private static object parse(string text, Type simpleType)
    {
        return TagValueCodec.Parse(text, simpleType);
    }
}
