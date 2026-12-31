#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Events.Schema;
using Marten.Internal;
using Marten.Internal.Operations;
using Marten.Services;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Dcb;

/// <summary>
/// One producer-side bump of <c>mt_dcb_tag_version</c>: a tag an appended event carries.
/// </summary>
/// <param name="TenantId">
/// #6484: the tenant of the stream whose event carries the tag -- the tenant its events are stored under. An append
/// made through <c>ForTenant(...)</c> is saved by the parent session, whose own tenant is not the events'.
/// </param>
internal readonly record struct DcbTagVersionBump(string TagTable, string TagValue, string TenantId);

/// <summary>
/// Producer-side bump for the DCB tag-version side table. Every save that appends
/// a tagged event (boundary or not) queues one of these per distinct
/// (tag_table, tag_value) tuple so the side table reflects every commit, not only
/// boundary saves. Without this hook, a plain
/// <c>session.Events.Append(streamId, taggedEvent)</c> would commit silently
/// without invalidating any in-flight DCB boundary that captured the prior
/// version — see #4591.
/// </summary>
/// <remarks>
/// Emits a single multi-row INSERT … ON CONFLICT DO UPDATE statement (mirroring
/// the per-statement <see cref="Marten.Events.Operations.InsertEventTagOperation"/>
/// shape: no RETURNING, empty PostprocessAsync) — that keeps the batch protocol
/// trivial. A previous design used N separate statements with RETURNING which
/// interleaved the batched result sets with neighbouring ops' result sets and
/// shifted reader positions in subtle ways.
/// </remarks>
internal class DcbTagVersionBumpOperation: IStorageOperation, NoDataReturnedCall
{
    private readonly EventGraph _events;
    private readonly IReadOnlyList<DcbTagVersionBump> _orderedEntries;

    public DcbTagVersionBumpOperation(
        EventGraph events,
        ICollection<DcbTagVersionBump> entries)
    {
        _events = events;

        // Deterministic order across concurrent appenders → no deadlocks when
        // two saves touch overlapping tag rows. Same rationale as
        // DcbTagVersionAssertion.
        _orderedEntries = Sort(entries);
    }

    /// <summary>
    /// The order in which every save takes the rows
    /// </summary>
    public static DcbTagVersionBump[] Sort(ICollection<DcbTagVersionBump> entries)
    {
        var sorted = new DcbTagVersionBump[entries.Count];
        entries.CopyTo(sorted, 0);
        Array.Sort(sorted, static (a, b) =>
            DcbTagVersionAssertion.CompareKeys(a.TagTable, a.TagValue, a.TenantId, b.TagTable, b.TagValue, b.TenantId));
        return sorted;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        var schema = _events.DatabaseSchemaName;
        var nextVersion = DcbTagVersionTable.NextVersionSql(_events);

        // One multi-row INSERT — VALUES list feeds straight into the
        // ON CONFLICT DO UPDATE that moves each row to a new version. Row-level locks are
        // taken in (tag_table, tag_value) sorted order via the index seek, so
        // concurrent appenders touching the same tag set can't deadlock.
        builder.Append("insert into ");
        builder.Append(schema);
        builder.Append(".mt_dcb_tag_version (tag_table, tag_value, tenant_id, version) values ");

        for (var i = 0; i < _orderedEntries.Count; i++)
        {
            if (i > 0) builder.Append(", ");
            builder.Append("(");

            var tableParam = builder.AppendParameter(_orderedEntries[i].TagTable);
            tableParam.NpgsqlDbType = NpgsqlDbType.Varchar;
            builder.Append(", ");

            var valueParam = builder.AppendParameter(_orderedEntries[i].TagValue);
            valueParam.NpgsqlDbType = NpgsqlDbType.Text;
            builder.Append(", ");

            var tenantParam = builder.AppendParameter(_orderedEntries[i].TenantId);
            tenantParam.NpgsqlDbType = NpgsqlDbType.Varchar;
            builder.Append(", ");
            builder.Append(nextVersion);
            builder.Append(")");
        }

        // #6035: the new version comes from the sequence, never version + 1, so a row a tombstone deleted and
        // this created again can't match a capture of the old row. `excluded.version` is the value the
        // insert drew, so each row draws one value.
        builder.Append(" on conflict (tag_table, tag_value, tenant_id) do update set version = excluded.version");
    }

    public Type DocumentType => typeof(IEvent);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        // No RETURNING; mirror InsertEventTagOperation's empty PostprocessAsync.
        // The outer OperationPage advances past our single result set on its own.
        return Task.CompletedTask;
    }

    public OperationRole Role() => OperationRole.Events;
}
