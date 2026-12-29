namespace Marten.Testing.Harness;

/// <summary>
///     marten#6518 (jasperfx#1321): rebuilding a projection one identity at a time.
/// </summary>
public partial class MartenComplianceFixture
{
    /// <summary>
    ///     The plan and queue of a rebuild are kept in <c>mt_rebuild_plan</c> and <c>mt_rebuild_queue</c>, behind
    ///     Marten's <c>IRebuildByIdentitySource</c>. <c>MartenDatabase.ReadRebuildByIdentityStatusAsync</c> reads the plan
    ///     row, and a projection batch writes no progression for a range whose <c>WritesProgression</c> is false.
    /// </summary>
    public override bool SupportsRebuildByIdentity => true;
}
