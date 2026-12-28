#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten.Events.Dcb;
using Marten.Events.Schema;
using Marten.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Marten.Events;

/// <summary>
///     #6231: the DCB tags of bulk-imported events, which the bulk paths write after the events themselves. In
///     <see cref="DcbStorageMode.TagTables" /> mode these are the <c>mt_event_tag_*</c> rows, one COPY per tag type;
///     in <see cref="DcbStorageMode.HStore" /> mode the tags already went out with the events in their own COPY. In
///     either mode every tag moves its <c>mt_dcb_tag_version</c> rows, exactly as an ordinary append's
///     <see cref="Operations.EventTagOperations.CollectDcbVersionBumps" /> does, so a boundary that read the tag
///     before the import conflicts with it.
/// </summary>
/// <remarks>
///     Before this, a bulk import in TagTables mode wrote no tag rows at all, and the imported events were silently
///     invisible to every tag query, <c>FetchForWritingByTags</c> and tag-grouped projection.
/// </remarks>
internal sealed class BulkEventTags
{
    private readonly EventGraph _events;
    private readonly bool _writeTagTables;
    private readonly bool _recordEventTypes;
    private readonly bool _conjoined;
    private readonly bool _archivedPartitioning;

    private readonly Dictionary<ITagTypeRegistration, List<TagRow>> _rows = new();
    private readonly HashSet<VersionKey> _versions = new();
    private int _rowCount;

    public BulkEventTags(EventGraph events)
    {
        _events = events;
        _writeTagTables = events.DcbStorageMode != DcbStorageMode.HStore;

        // #5887: anything but the default also keeps a version per (tag value, event type)
        _recordEventTypes = events.DcbConflictScope != DcbConflictScope.TagValue;
        _conjoined = events.TenancyStyle == TenancyStyle.Conjoined;
        _archivedPartitioning = events.UseArchivedStreamPartitioning;
    }

    /// <summary>Whether enough is pending that the streaming import should flush before taking more.</summary>
    public bool IsFull(int batchSize) => _rowCount >= batchSize || _versions.Count >= batchSize;

    /// <summary>
    ///     Collect the tags of one event that has already been given its sequence. A tag of a type that isn't
    ///     registered is skipped, as on the append path; <see cref="EventRegistry.ApplyEventTags" /> has already
    ///     refused an explicit one.
    /// </summary>
    public void Add(IEvent e, string tenantId)
    {
        var tags = e.Tags;
        if (tags == null || tags.Count == 0) return;

        for (var i = 0; i < tags.Count; i++)
        {
            var registration = _events.FindTagType(tags[i].TagType);
            if (registration == null) continue;

            var raw = registration.ExtractValue(tags[i].Value);
            if (raw == null) continue;

            if (_writeTagTables && !repeatsAnEarlierTag(tags, i, registration, raw))
            {
                if (!_rows.TryGetValue(registration, out var rows))
                {
                    rows = new List<TagRow>();
                    _rows[registration] = rows;
                }

                rows.Add(new TagRow(raw, tenantId, e.Sequence, e.IsArchived));
                _rowCount++;
            }

            // #6485: a version row is *DEFAULT*'s when the events are not conjoined
            var versionTenant = DcbTagVersionKeys.TenantFor(_events, tenantId);
            var tagValue = TagValueStringifier.Stringify(raw);
            _versions.Add(new VersionKey(registration.TableSuffix, tagValue, versionTenant));

            if (_recordEventTypes)
            {
                _versions.Add(new VersionKey(
                    DcbTagVersionKeys.ForEventType(registration.TableSuffix, e.EventTypeName), tagValue, versionTenant));
            }
        }
    }

    // A tag table's key is (value, [tenant_id], seq_id): the same tag twice on one event is one row, where the
    // append path's "on conflict do nothing" would quietly keep one and a COPY would fail the import.
    private bool repeatsAnEarlierTag(IReadOnlyList<EventTag> tags, int index, ITagTypeRegistration registration,
        object raw)
    {
        for (var j = 0; j < index; j++)
        {
            if (!ReferenceEquals(_events.FindTagType(tags[j].TagType), registration)) continue;
            if (Equals(registration.ExtractValue(tags[j].Value), raw)) return true;
        }

        return false;
    }

    /// <summary>
    ///     Write everything collected so far and start over. Must run on a connection that is not mid-COPY, and
    ///     after the events the tag rows point at.
    /// </summary>
    public async Task FlushAsync(NpgsqlConnection conn, int batchSize, CancellationToken cancellation)
    {
        if (_rowCount > 0)
        {
            foreach (var (registration, rows) in _rows)
            {
                if (rows.Count == 0) continue;

                await copyTagRowsAsync(conn, registration, rows, cancellation).ConfigureAwait(false);
                rows.Clear();
            }

            _rowCount = 0;
        }

        if (_versions.Count > 0)
        {
            await moveVersionsAsync(conn, batchSize, cancellation).ConfigureAwait(false);
            _versions.Clear();
        }
    }

    private async Task copyTagRowsAsync(NpgsqlConnection conn, ITagTypeRegistration registration,
        List<TagRow> rows, CancellationToken cancellation)
    {
        var columns = (_conjoined, _archivedPartitioning) switch
        {
            (true, true) => "value, tenant_id, seq_id, is_archived",
            (true, false) => "value, tenant_id, seq_id",
            (false, true) => "value, seq_id, is_archived",
            _ => "value, seq_id"
        };

        var copySql =
            $"COPY {EventTagTable.QualifiedNameFor(_events.DatabaseSchemaName, registration)}({columns}) FROM STDIN BINARY";

        await using var writer = await conn.BeginBinaryImportAsync(copySql, cancellation).ConfigureAwait(false);

        foreach (var row in rows)
        {
            await writer.StartRowAsync(cancellation).ConfigureAwait(false);
            await writeValueAsync(writer, registration, row.Value, cancellation).ConfigureAwait(false);

            if (_conjoined)
            {
                await writer.WriteAsync(row.TenantId, NpgsqlDbType.Varchar, cancellation).ConfigureAwait(false);
            }

            await writer.WriteAsync(row.Sequence, NpgsqlDbType.Bigint, cancellation).ConfigureAwait(false);

            if (_archivedPartitioning)
            {
                await writer.WriteAsync(row.IsArchived, NpgsqlDbType.Boolean, cancellation).ConfigureAwait(false);
            }
        }

        await writer.CompleteAsync(cancellation).ConfigureAwait(false);
    }

    // The value column's type follows the tag type's simple type, as EventTagTable declares it
    private static Task writeValueAsync(NpgsqlBinaryImporter writer, ITagTypeRegistration registration, object value,
        CancellationToken cancellation)
    {
        return value switch
        {
            Guid g => writer.WriteAsync(g, NpgsqlDbType.Uuid, cancellation),
            string s => writer.WriteAsync(s, NpgsqlDbType.Text, cancellation),
            int i => writer.WriteAsync(i, NpgsqlDbType.Integer, cancellation),
            long l => writer.WriteAsync(l, NpgsqlDbType.Bigint, cancellation),
            short s => writer.WriteAsync(s, NpgsqlDbType.Smallint, cancellation),
            DateOnly d => writeDayAsync(writer, d, cancellation),
            _ => throw new ArgumentOutOfRangeException(nameof(value),
                $"Unsupported tag value type '{value.GetType().Name}' for tag type '{registration.TagType.Name}'. Supported types: {string.Join(", ", TagValueCodec.SupportedValueTypes.Select(x => x.Name))}.")
        };
    }

    private static readonly int PostgresDateEpoch = new DateOnly(2000, 1, 1).DayNumber;

    // #6488: a date's binary form is its day count from 2000-01-01, written here as that int4. Npgsql's DateOnly writer
    // turns DateOnly.MinValue and MaxValue into -infinity and infinity, and the tag reads look for the day, which is
    // what mt_quick_append_events and every other tag write store.
    private static Task writeDayAsync(NpgsqlBinaryImporter writer, DateOnly day, CancellationToken cancellation)
    {
        return writer.WriteAsync(day.DayNumber - PostgresDateEpoch, NpgsqlDbType.Integer, cancellation);
    }

    /// <summary>
    ///     Give every tag the import touched a new version from the sequence, creating the row where there is none,
    ///     as <see cref="DcbTagVersionBumpOperation" /> does for an append. The rows are taken in ordinal order, the
    ///     order an append takes them in, so a concurrent append and an import can't deadlock.
    /// </summary>
    private async Task moveVersionsAsync(NpgsqlConnection conn, int batchSize, CancellationToken cancellation)
    {
        var ordered = _versions
            .OrderBy(x => x.TagTable, StringComparer.Ordinal)
            .ThenBy(x => x.TagValue, StringComparer.Ordinal)
            .ThenBy(x => x.TenantId, StringComparer.Ordinal)
            .ToArray();

        var sql = $"""
                   insert into {_events.DatabaseSchemaName}.{DcbTagVersionTable.TableName} (tag_table, tag_value, tenant_id, version)
                   select u.t, u.v, u.tenant, {DcbTagVersionTable.NextVersionSql(_events)}
                   from unnest(@tables, @values, @tenants) with ordinality as u(t, v, tenant, ord)
                   order by u.ord
                   on conflict (tag_table, tag_value, tenant_id) do update set version = excluded.version
                   """;

        var chunkSize = Math.Max(1, batchSize);
        for (var start = 0; start < ordered.Length; start += chunkSize)
        {
            var length = Math.Min(chunkSize, ordered.Length - start);
            var tables = new string[length];
            var values = new string[length];
            var tenants = new string[length];
            for (var i = 0; i < length; i++)
            {
                var key = ordered[start + i];
                tables[i] = key.TagTable;
                values[i] = key.TagValue;
                tenants[i] = key.TenantId;
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.Add(new NpgsqlParameter("tables", NpgsqlDbType.Array | NpgsqlDbType.Varchar) { Value = tables });
            cmd.Parameters.Add(new NpgsqlParameter("values", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values });
            cmd.Parameters.Add(new NpgsqlParameter("tenants", NpgsqlDbType.Array | NpgsqlDbType.Varchar) { Value = tenants });
            await cmd.ExecuteNonQueryAsync(cancellation).ConfigureAwait(false);
        }
    }

    private readonly record struct TagRow(object Value, string TenantId, long Sequence, bool IsArchived);

    private readonly record struct VersionKey(string TagTable, string TagValue, string TenantId);
}
