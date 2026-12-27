#nullable enable
using JasperFx.Events.Fetching;
using Marten.Internal.Sessions;

namespace Marten.Events.Fetching;

/// <summary>
/// A session's write-back to the aggregate write cache, which also points every natural key of an aggregate it
/// publishes at the stream the aggregate is cached under. That is what lets a fetch by natural key claim an entry
/// written back by any fetch, by stream id or by key.
/// </summary>
internal sealed class MartenAggregateWriteCacheSession: AggregateWriteCacheSession
{
    private readonly EventGraph _events;
    private readonly DocumentSessionBase _session;

    public MartenAggregateWriteCacheSession(EventGraph events, DocumentSessionBase session)
    {
        _events = events;
        _session = session;
    }

    protected override void OnPublished(AggregateCacheKey key, object aggregate)
    {
        _events.NaturalKeyStreams.Register(key, aggregate);

        // #6467: publishing is a hand-off, as in Polecat. The session gives up its own handle on the instance, so a
        // FetchLatest after the save reads the database instead of folding onto the instance the cache now holds.
        _session.EvictPublishedAggregate(key.DocumentType, aggregate);
    }
}
