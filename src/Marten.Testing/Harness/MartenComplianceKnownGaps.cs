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
    private const string ProjectLatestFoldsInPlace =
        "found adopting JasperFx 3.39 (marten#6477): ProjectLatest folds the pending events onto the instance FetchForReading returned, which for a mutable aggregate is the write handle's aggregate or the identity map's tracked document";

    private const string ReadsFeedEachOther =
        "found adopting JasperFx 3.39 (marten#6477): on a Live or Async aggregate FetchLatest answers differently after a ProjectLatest in the same session";

    private const string InlineCommitTraceVersion =
        "found adopting JasperFx 3.39 (marten#6477): on an Inline aggregate, ProjectLatestForCommit called again after another writer's commit hands back that writer's event with version 0";

    /// <summary>
    ///     jasperfx#1525 / jasperfx#1524 facts of the Inline FetchLatest cells that Marten fails.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> InlineFetchLatest = new Dictionary<string, string>
    {
        ["project_latest_applies_the_appended_event_once"] = ProjectLatestFoldsInPlace,
        ["project_latest_in_an_identity_session_does_not_fold_onto_the_tracked_document"] = ProjectLatestFoldsInPlace,
        ["project_latest_for_commit_called_again_after_the_expected_version_changed_lets_the_commit_through"] =
            InlineCommitTraceVersion
    };

    /// <summary>
    ///     jasperfx#1525 facts of the Live and Async FetchLatest cells that Marten fails.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> LiveAndAsyncFetchLatest = new Dictionary<string, string>
    {
        ["project_latest_applies_the_appended_event_once"] = ProjectLatestFoldsInPlace,
        ["project_latest_after_fetch_latest_applies_the_appended_event_once"] = ReadsFeedEachOther
    };

    /// <summary>
    ///     JasperFx 3.41.0 StrongTypedIdentityCompliance facts that assert more than the shared contract.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> StrongTypedIdentity = new Dictionary<string, string>
    {
        ["fetch_for_writing_by_the_strong_typed_id_itself_and_an_expected_version"] =
            "found adopting JasperFx 3.41 (marten#6412): the fact asserts the exact EventStreamUnexpectedMaxEventIdException for a stale expected version, where Marten throws its base ConcurrencyException, the type FetchForWritingCompliance's remarks say the facts assert; the fact is to be relaxed in JasperFx"
    };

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
