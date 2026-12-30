#nullable enable
using System.Numerics;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Events.Daemon.Internals;

/// <summary>
///     marten#6005: WHERE clause filter that limits event fetching to the streams of one shard of a projection with a
///     <see cref="AsyncOptions.ShardCount" />.
/// </summary>
/// <remarks>
///     <para>
///     The slice of a stream is defined by <see cref="StreamSlices" />, and <b>can never change</b>: the first ten bits
///     of the SHA-256 of the stream id's bytes. <see cref="SliceSql" /> is that definition in SQL. The bytes are
///     <c>uuid_send()</c> for a Guid, which gives them in network order, and <c>convert_to(..., 'UTF8')</c> for a
///     string. A cast of the text to <c>bytea</c> would read a backslash as an escape.
///     </para>
///     <para>
///     A range is a power of two of slices that starts at a multiple of its size, so its slices are the ones that
///     share their first bits. The filter compares those bits, which hashes a row once where a comparison of the slice
///     number with both ends would hash it up to four times.
///     </para>
///     <para>
///     The CASE around it is for the planner. PostgreSQL has no statistics for the hash and takes a comparison with it
///     to match one row in 200, so it expects a scan of the whole range to find a page and starts parallel workers for
///     500 rows. For a CASE it assumes one row in two, and reads the events in order until the page is full. With a
///     quarter of the streams in a table of 1 million events that was 1.6 ms for a page against 3.6 ms.
///     </para>
/// </remarks>
internal sealed class SliceRangeFilter: ISqlFragment
{
    private readonly string _sql;

    public SliceRangeFilter(StreamIdentity streamIdentity, SliceRange range)
    {
        Range = range;
        _sql = $"case when {predicateFor(HashSql(streamIdentity, "d.stream_id"), range)} then true else false end";
    }

    public SliceRange Range { get; }

    /// <summary>The SHA-256 of a stream id, as <c>bytea</c>.</summary>
    internal static string HashSql(StreamIdentity streamIdentity, string column)
        => streamIdentity == StreamIdentity.AsGuid
            ? $"sha256(uuid_send({column}))"
            : $"sha256(convert_to({column}, 'UTF8'))";

    /// <summary>The slice of a stream id as a number, the SQL of <c>StreamSlices.For()</c>.</summary>
    internal static string SliceSql(StreamIdentity streamIdentity, string column)
    {
        var hash = HashSql(streamIdentity, column);
        return $"((get_byte({hash}, 0) << 2) | (get_byte({hash}, 1) >> 6))";
    }

    private static string predicateFor(string hash, SliceRange range)
    {
        // The ten bits of a slice are the first byte and two bits of the second. This many of them are the same for
        // every slice of the range.
        var bits = BitOperations.Log2((uint)range.ShardCount);

        var first = bitsOf($"get_byte({hash}, 0)", range.First >> 2, bits > 8 ? 8 : bits);
        return bits <= 8
            ? first

            // Only for 512 or 1,024 shards, and only evaluated for one row in 256
            : $"{first} and {bitsOf($"get_byte({hash}, 1)", (range.First & 3) << 6, bits - 8)}";
    }

    // The first bits of a byte have to be those of the value
    private static string bitsOf(string @byte, int value, int bits)
        => bits == 8 ? $"{@byte} = {value}" : $"({@byte} & {256 - (1 << (8 - bits))}) = {value}";

    public void Apply(ICommandBuilder builder)
    {
        builder.Append(_sql);
    }
}
