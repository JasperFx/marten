#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using JasperFx.Events.Projections;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     A projection that has progression rows of its own. The version is the one in the rows' names, where 0 and 1 are the
///     same: neither is written.
/// </summary>
internal sealed record SwitchoverMember(string Name, uint Version)
{
    public uint RowVersion => Math.Max(1, Version);

    /// <summary>The start of the names of its rows: <c>Trip:</c>, or <c>Trip:V2:</c>.</summary>
    public string RowPrefix => RowVersion > 1 ? $"{Name}:V{RowVersion}:" : Name + ":";

    public SwitchoverMember ForCopy() => this with { Name = Name + ProgressionRows.CopySuffix };
}

/// <summary>
///     marten#6519: everything that is switched together. For most projections that is one table. For a composite it is the
///     tables of all its members, which read each other, so they can only change places in one transaction.
/// </summary>
/// <param name="Members">The projection first, then the members of a composite. Each has progression rows.</param>
internal sealed record SwitchoverGroup(
    string ProjectionName,
    uint Version,
    IReadOnlyList<SwitchoverMember> Members,
    IReadOnlyList<SwitchoverTable> Tables)
{
    public SwitchoverMember Projection => Members[0];

    public override string ToString() => Version > 1 ? $"{ProjectionName} (version {Version})" : ProjectionName;

    /// <summary>
    ///     Kept beside the record of a copy. A later deployment can rename a table or take a member out of a composite, and
    ///     going back or dropping still has to find the tables the copy was made with.
    /// </summary>
    public string TablesToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var table in Tables)
            {
                writer.WriteStartObject();
                writer.WriteString("name", table.Name);
                writer.WriteString("live", table.Live);
                writer.WriteString("shadow", table.Shadow);
                writer.WriteString("retired", table.Retired);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static IReadOnlyList<SwitchoverTable> TablesFromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(x => new SwitchoverTable(
            x.GetProperty("name").GetString()!, x.GetProperty("live").GetString()!,
            x.GetProperty("shadow").GetString()!, x.GetProperty("retired").GetString()!)).ToList();
    }

    /// <summary>What differs between the tables a copy was made with and the ones that are deployed now, or null.</summary>
    public string? DescribeDifference(IReadOnlyList<SwitchoverTable> recorded)
    {
        var gone = recorded.Except(Tables).Select(x => x.ToString()).ToList();
        var added = Tables.Except(recorded).Select(x => x.ToString()).ToList();
        if (gone.Count == 0 && added.Count == 0) return null;

        return string.Join(" ", new[]
        {
            gone.Count > 0 ? $"No longer written by the projection: {string.Join(", ", gone)}." : null,
            added.Count > 0 ? $"Not in the copy: {string.Join(", ", added)}." : null
        }.Where(x => x != null));
    }
}

/// <summary>marten#6519: the names of a projection's rows in <c>mt_event_progression</c>, seen from SQL.</summary>
internal static class ProgressionRows
{
    public const string CopySuffix = ShardName.CopySuffix;

    /// <summary>The condition for every row of the members, whatever their shard and tenant.</summary>
    public static string Of(IEnumerable<SwitchoverMember> members) => matching("name", members);

    /// <summary>The same for <c>mt_rebuild_plan</c> and <c>mt_rebuild_queue</c>, where a rebuild by identity has its place.</summary>
    public static string PlansOf(IEnumerable<SwitchoverMember> members) => matching("shard_name", members);

    // As ProgressionGuard reads a name: projection, then V and the version when that is above 1
    private static string matching(string column, IEnumerable<SwitchoverMember> members)
        => $"(pg_catalog.split_part({column}, ':', 1), case when pg_catalog.split_part({column}, ':', 2) ~ '^V[0-9]+$' " +
           $"then pg_catalog.substr(pg_catalog.split_part({column}, ':', 2), 2)::integer else 1 end) in ({pairs(members)})";

    /// <summary>The same for <c>mt_projection_generations</c>.</summary>
    public static string GenerationsOf(IEnumerable<SwitchoverMember> members)
        => $"(projection_name, version) in ({pairs(members)})";

    private static string pairs(IEnumerable<SwitchoverMember> members)
        => string.Join(", ", members.Select(x => $"({Sql.Literal(x.Name)}, {x.RowVersion})"));

    /// <summary>The part of a row's name after the projection and its version: the shard key, and the tenant if there is one.</summary>
    public static string SlotOf(SwitchoverMember member, string row) => row[member.RowPrefix.Length..];
}
