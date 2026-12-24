#nullable enable
using System.Collections.Generic;
using JasperFx.Core;

namespace Marten.Exceptions;

/// <summary>
///     The members of the prior version that a composite projection keeps are not the members that version has in the
///     database. Thrown before that version runs, because it would stop, or silently leave a member behind.
/// </summary>
public class PriorProjectionMembersException: MartenException
{
    public PriorProjectionMembersException(string projectionName, uint priorVersion, string database,
        IReadOnlyList<string> problems): base(
        $"Composite projection '{projectionName}' keeps prior version {priorVersion}, but its members are not the ones that version has in database '{database}': {problems.Join(" ")}")
    {
        ProjectionName = projectionName;
        PriorVersion = priorVersion;
        Problems = problems;
    }

    public string ProjectionName { get; }

    public uint PriorVersion { get; }

    public IReadOnlyList<string> Problems { get; }
}
