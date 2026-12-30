namespace Marten.Testing.Harness;

/// <summary>
///     marten#6005: one projection as several shards.
/// </summary>
public partial class MartenComplianceFixture
{
    /// <summary>
    ///     A shard with a range of the streams loads its own with <c>SliceRangeFilter</c>, and a rebuild deletes the
    ///     progression rows of every number of shards.
    /// </summary>
    public override bool SupportsShardCount => true;
}
