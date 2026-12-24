#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Projections;
using Marten.Exceptions;
using Marten.Storage;
using Weasel.Postgresql;

namespace Marten.Events.Projections;

/// <summary>
///     marten#6420: compares the members of the prior version that a composite keeps with the progression that an earlier
///     release left in a database.
/// </summary>
/// <remarks>
///     A composite writes its own progression and that of every member in one transaction. So a member it does not have
///     yet has no row, and that would stop the prior version at its first event. And a row that was written in the last
///     transaction of the composite, by a member this release does not know, is of a member that was removed from the
///     code. It would stay behind without anybody being told, and the earlier release could not run again either.
/// </remarks>
internal static class PriorCompositeMembers
{
    private readonly record struct Row(ShardName Name, long Sequence, DateTimeOffset At);

    public static async Task AssertMatchAsync(DocumentStore store, IMartenDatabase database, CancellationToken token)
    {
        var composites = store.Options.Projections.All.OfType<CompositeProjection>()
            .Where(x => x.PriorVersion.HasValue && store.ProjectionVersions.IsKept(x.Name)).ToArray();
        if (composites.Length == 0) return;

        var rows = await fetchAsync(store, database, token).ConfigureAwait(false);
        var known = namesIn(store);

        foreach (var composite in composites)
        {
            var problems = findProblems(composite, rows, known).Distinct().ToArray();
            if (problems.Length > 0)
            {
                throw new PriorProjectionMembersException(composite.Name, composite.PriorVersion!.Value,
                    database.Identifier, problems);
            }
        }
    }

    private static IEnumerable<string> findProblems(CompositeProjection composite, IReadOnlyList<Row> rows,
        IReadOnlySet<string> known)
    {
        var version = composite.PriorVersion!.Value;
        var method = composite.KeepsServedVersion ? nameof(composite.UpToVersion) : nameof(composite.KeepPriorVersion);
        var ofVersion = rows.Where(x => x.Name.Version == version).ToArray();
        var members = composite.PriorProjections();
        var isNew = composite.AllProjections().Select(x => x.Name)
            .Except(members.Select(x => x.Name), StringComparer.OrdinalIgnoreCase).ToArray();

        // One for each tenant, on a store with events that are partitioned by tenant
        foreach (var parent in ofVersion.Where(x => x.Name.Name.EqualsIgnoreCase(composite.Name) && x.Sequence > 0))
        {
            var others = ofVersion.Where(x =>
                    x.Name.TenantId == parent.Name.TenantId && !x.Name.Name.EqualsIgnoreCase(composite.Name))
                .ToArray();

            foreach (var member in members.Where(x => others.All(row => !row.Name.Name.EqualsIgnoreCase(x.Name))))
            {
                yield return
                    $"Member '{member.Name}' is not in version {version}. Say that it is new with {method}({version}, prior => prior.Without<{member.ImplementationType.NameInCode()}>()).";
            }

            foreach (var other in others.Where(x => x.Sequence == parent.Sequence && x.At == parent.At))
            {
                var name = other.Name.Name;
                if (isNew.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    yield return
                        $"Member '{name}' is in version {version}, but Without() says that it is new. Remove that, or use Replace() if the current code cannot write its documents.";
                }
                else if (!known.Contains(name))
                {
                    yield return
                        $"Version {version} has a member '{name}' that this release does not have. Keep it up to date for as long as version {version} is served with {method}({version}, prior => prior.Add(...)) and the projection it had, or say with prior.Without(\"{name}\") that nobody needs it any more. After that an earlier release can't continue version {version}.";
                }
            }
        }
    }

    // Everything that can have progression in this release
    private static IReadOnlySet<string> namesIn(DocumentStore store)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in store.Options.Projections.All)
        {
            names.Add(source.Name);
            if (source is not CompositeProjection composite) continue;

            foreach (var member in composite.AllProjections().Concat(composite.PriorProjections())) names.Add(member.Name);
            names.UnionWith(composite.AbandonedPriorMembers);
        }

        foreach (var shard in store.Options.Projections.AllShards()) names.Add(shard.Name.Name);

        return names;
    }

    private static async Task<IReadOnlyList<Row>> fetchAsync(DocumentStore store, IMartenDatabase database,
        CancellationToken token)
    {
        var rows = new List<Row>();
        await using var conn = database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        await using var command = conn.CreateCommand(
            $"select name, last_seq_id, last_updated from {store.Options.EventGraph.ProgressionTable} where last_seq_id is not null and last_updated is not null");
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (ShardName.TryParse(reader.GetString(0), out var name) && name != null)
            {
                rows.Add(new Row(name, reader.GetInt64(1),
                    await reader.GetFieldValueAsync<DateTimeOffset>(2, token).ConfigureAwait(false)));
            }
        }

        return rows;
    }
}
