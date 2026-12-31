#nullable enable
using System.Collections.Generic;
using System.Linq;

namespace Marten.Events.Daemon.Switchover;

/// <summary>A reason not to switch, or something to know. The code is stable text for machines.</summary>
internal sealed record SwitchProblem(string Code, string Message)
{
    /// <summary>The live name of the shard, when it is about one.</summary>
    public string? Shard { get; init; }

    public string? Tenant { get; init; }

    /// <summary>The member of a composite it is about.</summary>
    public string? Member { get; init; }

    public long? Count { get; init; }

    /// <summary>On a notice: nobody switches by himself before a person has looked at this.</summary>
    public bool NeedsPerson { get; init; }
}

/// <summary>marten#6519: everything that stands in the way of a switch, not only the first thing.</summary>
internal sealed class SwitchFindings
{
    private readonly List<SwitchProblem> _problems = [];
    private readonly List<SwitchProblem> _notices = [];

    public IReadOnlyList<SwitchProblem> Problems => _problems;
    public IReadOnlyList<SwitchProblem> Notices => _notices;
    public bool Ok => _problems.Count == 0;

    public void Refuse(string code, string message) => Refuse(new SwitchProblem(code, message));

    // The checks run more than once, and say the same each time
    public void Refuse(SwitchProblem problem)
    {
        if (!_problems.Contains(problem)) _problems.Add(problem);
    }

    public void Notice(string code, string message) => Notice(new SwitchProblem(code, message));

    public void Notice(SwitchProblem notice)
    {
        if (!_notices.Contains(notice)) _notices.Add(notice);
    }

    /// <summary>All of the names, up to a length that can still be read.</summary>
    public static string List(IEnumerable<string> items)
    {
        var all = items.ToList();
        if (all.Count == 0) return "nothing";
        return all.Count <= 20 ? string.Join(", ", all) : string.Join(", ", all.Take(20)) + $" and {all.Count - 20} more";
    }
}
