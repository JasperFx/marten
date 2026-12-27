using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using JasperFx.Events.Fetching;
using Marten.Events.Fetching;
using Marten.Exceptions;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.FetchForWriting;

/// <summary>
///     The opt in aggregate snapshot cache for FetchForWriting: the cache's own take-on-read contract.
/// </summary>
public class caching_async_aggregates_for_writing: OneOffConfigurationsContext
{
    // jasperfx#1530: a cold fetch, a hit folding the delta, a stale entry, optimistic concurrency against a warm cache,
    // a cache ahead of the database, tenants and the opt-in are AggregateWriteCacheCompliance facts for the Async
    // lifecycle now. The take-on-read contract of the cache itself stays here.

    [Fact]
    public void take_is_exclusive_so_two_readers_cannot_share_one_mutable_instance()
    {
        var cache = new RecentlyUsedAggregateWriteCache(10);
        var key = new AggregateCacheKey(typeof(SimpleAggregate), "db", "*DEFAULT*", Guid.NewGuid());
        cache.Store(key, new SimpleAggregate(), 4);

        cache.TryTake(key, out var first, out var firstVersion).ShouldBeTrue();
        first.ShouldNotBeNull();
        firstVersion.ShouldBe(4);

        // Take-on-read: the second caller misses and takes the uncached path rather than folding delta
        // events onto the same instance the first caller is holding.
        cache.TryTake(key, out _, out _).ShouldBeFalse();
    }
}

/// <summary>
///     Test double with the same take-on-read contract as the real cache, but with the guts exposed so a
///     test can seed a deliberately stale or wrong entry.
/// </summary>
public class MartenTestAggregateWriteCache: IAggregateWriteCache
{
    private readonly ConcurrentDictionary<AggregateCacheKey, (object Aggregate, long Version)> _entries = new();

    public long Hits { get; private set; }
    public long Misses { get; private set; }

    public IReadOnlyList<AggregateCacheKey> Keys => _entries.Keys.ToList();

    public bool TryTake(AggregateCacheKey key, [NotNullWhen(true)] out object? aggregate, out long version)
    {
        if (_entries.TryRemove(key, out var entry))
        {
            aggregate = entry.Aggregate;
            version = entry.Version;
            Hits++;
            return true;
        }

        aggregate = default;
        version = 0;
        Misses++;
        return false;
    }

    public void Store(AggregateCacheKey key, object aggregate, long version)
    {
        _entries[key] = (aggregate, version);
    }

    public void Evict(AggregateCacheKey key)
    {
        _entries.TryRemove(key, out _);
    }

    // The write-back (AggregateWriteCacheSession.Flush, jasperfx#1050) goes through StoreIfNewer. Its default
    // is a TryTake then a Store, which would count every write-back as a fetch's hit or miss.
    public bool StoreIfNewer(AggregateCacheKey key, object aggregate, long version)
    {
        var stored = true;
        _entries.AddOrUpdate(key, (aggregate, version), (_, existing) =>
        {
            if (existing.Version <= version) return (aggregate, version);

            stored = false;
            return existing;
        });

        return stored;
    }

    public AggregateCacheKey SingleKey()
    {
        return _entries.Keys.Single();
    }

    public (object Aggregate, long Version) SingleEntry()
    {
        return _entries.Values.Single();
    }

    public void Overwrite(AggregateCacheKey key, object aggregate, long version)
    {
        _entries[key] = (aggregate, version);
    }
}
