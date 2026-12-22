using System.Collections.Generic;
using Xunit;

namespace Marten.Testing.Harness;

/// <summary>
///     Shared compliance facts that fail on Marten today because of a filed Marten bug. The suites gate these facts
///     with a flag that also covers dozens of facts Marten passes, so switching the flag off would hide those too.
///     Instead the enrolment names the failing facts and skips just those, after the fixture is initialized so the
///     suite's disposal stays symmetric. Remove an entry when its issue is fixed.
/// </summary>
public static class MartenComplianceKnownGaps
{
    /// <summary>
    ///     Skips the running fact if its method name is a key of <paramref name="gaps" />; the value names the issue.
    /// </summary>
    public static void SkipIfKnownGap(IReadOnlyDictionary<string, string> gaps)
    {
        var method = TestContext.Current.TestMethod?.MethodName;
        if (method != null && gaps.TryGetValue(method, out var issue))
        {
            Assert.Skip($"Known Marten gap, {issue}: skipped until it is fixed.");
        }
    }
}
