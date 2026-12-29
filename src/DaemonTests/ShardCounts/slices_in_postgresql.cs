#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events.Daemon.Internals;
using Marten.Testing.Harness;
using Npgsql;
using NpgsqlTypes;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.ShardCounts;

/// <summary>
///     marten#6005: the slice of a stream as PostgreSQL computes it. A shard's loader asks the database which streams
///     are its own, and the daemon asks .NET, so the two have to agree for every stream there will ever be.
/// </summary>
/// <remarks>
///     <b>Never change a value here.</b> They are the ones JasperFx's <c>StreamSlicesTests</c> pins for .NET, and were
///     computed with neither, by Python's <c>hashlib</c>.
/// </remarks>
public class slices_in_postgresql
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static async Task<List<T>> queryAsync<T>(string sql, params (string Name, object Value, NpgsqlDbType Type)[] parameters)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand(sql, conn);
        foreach (var (name, value, type) in parameters) command.Parameters.AddWithValue(name, type, value);

        var values = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(Cancellation);
        while (await reader.ReadAsync(Cancellation)) values.Add(await reader.GetFieldValueAsync<T>(0, Cancellation));
        return values;
    }

    private static readonly string GuidSlice = SliceRangeFilter.SliceSql(StreamIdentity.AsGuid, "d.stream_id");
    private static readonly string StringSlice = SliceRangeFilter.SliceSql(StreamIdentity.AsString, "d.stream_id");

    [Fact]
    public void the_expressions()
    {
        GuidSlice.ShouldBe(
            "((get_byte(sha256(uuid_send(d.stream_id)), 0) << 2) | (get_byte(sha256(uuid_send(d.stream_id)), 1) >> 6))");
        StringSlice.ShouldBe(
            "((get_byte(sha256(convert_to(d.stream_id, 'UTF8')), 0) << 2) | (get_byte(sha256(convert_to(d.stream_id, 'UTF8')), 1) >> 6))");
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000", 221)] // digest starts with 0x3747
    [InlineData("00000000-0000-0000-0000-000000000001", 496)] // 0x7c3c
    [InlineData("01234567-89ab-cdef-0123-456789abcdef", 136)] // 0x223e
    [InlineData("6f9619ff-8b86-d011-b42d-00c04fc964ff", 968)] // 0xf23b
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff", 363)] // 0x5ac6
    [InlineData("018f3b1c-7e2a-7c3d-9a4b-5c6d7e8f9a0b", 792)] // 0xc610
    public async Task the_slice_of_a_guid(string id, int slice)
    {
        (await queryAsync<int>($"select {GuidSlice} from (select :id as stream_id) as d",
            ("id", Guid.Parse(id), NpgsqlDbType.Uuid))).Single().ShouldBe(slice);
        StreamSlices.For(Guid.Parse(id)).ShouldBe(slice);
    }

    [Theory]
    [InlineData("", 910)] // 0xe3b0
    [InlineData("a", 810)] // 0xca97
    [InlineData("A", 342)] // 0x559a
    [InlineData("order-1", 46)] // 0x0baf
    [InlineData("order-2", 245)] // 0x3d5e
    [InlineData("orders/2027/00042", 519)] // 0x81ee
    [InlineData("\u00c6r\u00f8sk\u00f8bing", 645)] // 0xa155
    [InlineData("\u6771\u4eac", 76)] // 0x1300
    [InlineData("back\\slash", 82)] // 0x1498, and an error for a cast to bytea
    [InlineData("\U0001F469\u200D\U0001F680", 747)] // 0xbaf3
    public async Task the_slice_of_a_string(string key, int slice)
    {
        (await queryAsync<int>($"select {StringSlice} from (select :key as stream_id) as d",
            ("key", key, NpgsqlDbType.Varchar))).Single().ShouldBe(slice);
        StreamSlices.For(key).ShouldBe(slice);
    }

    [Fact]
    public async Task postgresql_and_dotnet_agree_on_many_streams()
    {
        var ids = Enumerable.Range(0, 5000).Select(_ => Guid.NewGuid()).ToArray();
        (await queryAsync<int>(
                $"select {GuidSlice} from unnest(:ids) with ordinality as d(stream_id, n) order by n",
                ("ids", ids, NpgsqlDbType.Array | NpgsqlDbType.Uuid)))
            .ShouldBe(ids.Select(StreamSlices.For));

        var random = new Random(6005);
        const string alphabet = "abcXYZ019 -_/\\'\"%:.\u00e9\u00df\u03a9\u6771\u4eac";
        var keys = Enumerable.Range(0, 5000)
            .Select(_ => new string(Enumerable.Range(0, random.Next(1, 60))
                .Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray()))
            .ToArray();
        (await queryAsync<int>(
                $"select {StringSlice} from unnest(:keys) with ordinality as d(stream_id, n) order by n",
                ("keys", keys, NpgsqlDbType.Array | NpgsqlDbType.Varchar)))
            .ShouldBe(keys.Select(StreamSlices.For));
    }

    /// <summary>The filter compares the first bits of the hash, and not the slice number. It has to mean the same.</summary>
    [Theory]
    [InlineData(StreamIdentity.AsGuid)]
    [InlineData(StreamIdentity.AsString)]
    public async Task the_filter_of_a_range_takes_exactly_its_slices(StreamIdentity identity)
    {
        var slice = identity == StreamIdentity.AsGuid ? GuidSlice : StringSlice;
        var streams = identity == StreamIdentity.AsGuid
            ? "select md5(n::text)::uuid as stream_id from generate_series(1, 20000) as n"
            : "select 'stream-' || n as stream_id from generate_series(1, 20000) as n";

        for (var shardCount = 2; shardCount <= StreamSlices.Count; shardCount *= 2)
        {
            // Every range where there are few, and the first, a few in the middle and the last where there are many
            var ranges = SliceRange.For(shardCount);
            foreach (var range in ranges.Where((_, i) => shardCount <= 16 || i < 3 || i > shardCount - 3 || i % 97 == 0))
            {
                var builder = new CommandBuilder();
                new SliceRangeFilter(identity, range).Apply(builder);
                var filter = builder.ToString();

                (await queryAsync<long>(
                        $"select count(*) from ({streams}) as d where ({filter}) <> ({slice} between {range.First} and {range.Last})"))
                    .Single().ShouldBe(0, $"{range}: {filter}");
            }
        }
    }

    [Fact]
    public void a_row_is_hashed_once()
    {
        static string sqlFor(string shardKey)
        {
            SliceRange.TryParse(shardKey, out var range).ShouldBeTrue();
            var builder = new CommandBuilder();
            new SliceRangeFilter(StreamIdentity.AsGuid, range).Apply(builder);
            return builder.ToString();
        }

        sqlFor("0256-0511").ShouldBe(
            "case when (get_byte(sha256(uuid_send(d.stream_id)), 0) & 192) = 64 then true else false end");
        sqlFor("0004-0007").ShouldBe(
            "case when get_byte(sha256(uuid_send(d.stream_id)), 0) = 1 then true else false end");
        sqlFor("0007-0007").ShouldBe(
            "case when get_byte(sha256(uuid_send(d.stream_id)), 0) = 1 and (get_byte(sha256(uuid_send(d.stream_id)), 1) & 192) = 192 then true else false end");
    }
}
