#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     marten#6519: which documents only one side has, by id. A document that application code deleted is still in the copy,
///     and a switch would bring it back.
/// </summary>
/// <remarks>
///     Live and copy are never at the same position while both run. So what differs is looked at again when the copy has
///     passed where the live side was, and only what still differs counts.
/// </remarks>
internal sealed class DocumentComparison
{
    // More than this is not the copy being behind, and is only counted
    internal const int MostToLookAtAgain = 10_000;
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

    private readonly TableCatalog _catalog;
    private readonly string _progression;
    private readonly SwitchoverGroup _group;
    private readonly TablePlace _place;

    public DocumentComparison(TableCatalog catalog, string progression, SwitchoverGroup group, TablePlace place)
    {
        _catalog = catalog;
        _progression = progression;
        _group = group;
        _place = place;
    }

    private sealed record Side(SwitchoverTable Table, string OnlyIn, string NotIn, bool HasTenant, bool SoftDeleted, string IdType, bool IsCopy, string? Member)
    {
        // A soft deleted document is one that isn't there, on either side
        public string Condition => $"{(SoftDeleted ? "not a.mt_deleted and " : string.Empty)}not exists (select 1 from {NotIn} b where b.id = a.id" +
                                   $"{(HasTenant ? " and b.tenant_id = a.tenant_id" : string.Empty)}{(SoftDeleted ? " and not b.mt_deleted" : string.Empty)})";

        public string Key => $"{(HasTenant ? "a.tenant_id::text" : "''::text")}, a.id::text";
    }

    public async Task RunAsync(SwitchFindings findings, CancellationToken token)
    {
        var suspects = new List<(Side Side, List<(string Tenant, string Id)> Ids)>();
        for (var i = 0; i < _group.Tables.Count; i++)
        {
            foreach (var side in await sidesAsync(i).ConfigureAwait(false))
            {
                var ids = await _catalog.QueryAsync($"select {side.Key} from {side.OnlyIn} a where {side.Condition} limit {MostToLookAtAgain + 1}",
                    r => (r.GetString(0), r.GetString(1))).ConfigureAwait(false);

                if (ids.Count > MostToLookAtAgain)
                {
                    report(findings, side, await _catalog.ScalarAsync<long>($"select count(*) from {side.OnlyIn} a where {side.Condition}").ConfigureAwait(false), ids);
                }
                else if (ids.Count > 0)
                {
                    suspects.Add((side, ids));
                }
            }
        }

        if (suspects.Count == 0) return;
        await copyHasPassedAsync(token).ConfigureAwait(false);

        foreach (var (side, ids) in suspects)
        {
            var still = await _catalog.QueryAsync(
                $"select {side.Key} from unnest($1::text[], $2::text[]) as s(tenant, id) join {side.OnlyIn} a on a.id = s.id::{side.IdType}" +
                $"{(side.HasTenant ? " and a.tenant_id = s.tenant" : string.Empty)} where {side.Condition}",
                r => (r.GetString(0), r.GetString(1)), ids.Select(x => x.Tenant).ToArray(), ids.Select(x => x.Id).ToArray()).ConfigureAwait(false);
            if (still.Count > 0) report(findings, side, still.Count, still);
        }
    }

    private async Task<Side[]> sidesAsync(int index)
    {
        var table = _group.Tables[index];

        // The members of a composite come after it, in the order of their tables
        var member = _group.Members.Count > 1 ? _group.Members[index + 1].Name : null;
        var columns = (await _catalog.QueryAsync(
            """
            select attname::text, pg_catalog.format_type(atttypid, atttypmod) from pg_catalog.pg_attribute
            where attrelid = $1::text::pg_catalog.regclass and attnum > 0 and not attisdropped
            """, r => (Name: r.GetString(0), Type: r.GetString(1)), table.In(TablePlace.Live)).ConfigureAwait(false)).ToDictionary(x => x.Name, x => x.Type);

        Side side(TablePlace onlyIn, TablePlace notIn) => new(table, table.In(onlyIn), table.In(notIn),
            columns.ContainsKey("tenant_id"), columns.ContainsKey("mt_deleted"), columns["id"], onlyIn != TablePlace.Live, member);

        return [side(_place, TablePlace.Live), side(TablePlace.Live, _place)];
    }

    private static void report(SwitchFindings findings, Side side, long count, List<(string Tenant, string Id)> ids)
    {
        var some = string.Join(", ", ids.Take(5).Select(x => x.Tenant.Length == 0 ? x.Id : $"{x.Id} (tenant {x.Tenant})"));
        findings.Notice(side.IsCopy
            ? new SwitchProblem(ProjectionCopyCodes.DocumentsOnlyInCopy,
                $"Documents of the copy of {side.Table} that the live table doesn't have: {count}, for example {some}. If application code deleted them, a switch brings them back.")
            {
                Count = count, Member = side.Member, NeedsPerson = true
            }
            : new SwitchProblem(ProjectionCopyCodes.DocumentsOnlyInLive,
                $"Documents of the live table {side.Table} that the copy doesn't have: {count}, for example {some}. If application code stored them, they are gone after a switch.")
            {
                Count = count, Member = side.Member
            });
    }

    // Until each shard of the copy is at least where the live one is now. One that stands still isn't waited for forever
    private async Task copyHasPassedAsync(CancellationToken token)
    {
        var live = await positionsAsync(_group.Projection).ConfigureAwait(false);
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < LongestWait)
        {
            var copy = await positionsAsync(_group.Projection.ForCopy()).ConfigureAwait(false);
            if (live.All(x => copy.GetValueOrDefault(x.Key) >= x.Value)) return;

            await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
        }
    }

    private async Task<Dictionary<string, long>> positionsAsync(SwitchoverMember member)
        => (await _catalog.QueryAsync(
                $"select name::text, last_seq_id from {_progression} where {ProgressionRows.Of([member])} and last_seq_id > 0",
                r => (Name: r.GetString(0), Position: r.GetInt64(1))).ConfigureAwait(false))
            .ToDictionary(x => ProgressionRows.SlotOf(member, x.Name), x => x.Position);
}
