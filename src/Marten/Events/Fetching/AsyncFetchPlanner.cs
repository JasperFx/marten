using System;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Projections;
using Marten.Internal.Storage;
using Marten.Schema;

namespace Marten.Events.Fetching;

internal class AsyncFetchPlanner: IFetchPlanner
{
    public bool TryMatch<TDoc, TId>(IEventIdentityStrategy<TId> identity,
        StoreOptions options,
        [NotNullWhen(true)] out IAggregateFetchPlan<TDoc, TId>? plan) where TDoc : class where TId : notnull
        => TryMatch(identity, options, options.Providers, out plan);

    public bool TryMatch<TDoc, TId>(IEventIdentityStrategy<TId> identity, StoreOptions options,
        IProviderGraph providers,
        [NotNullWhen(true)] out IAggregateFetchPlan<TDoc, TId>? plan) where TDoc : class where TId : notnull
    {
        // #5144: a null identity strategy means planning came down the natural-key branch. These
        // lifecycle planners match on the projection alone, so without this they would happily hand
        // back a plan holding that null and fail later with a bare NullReferenceException.
        if (identity is null)
        {
            plan = null;
            return false;
        }

        if (options.Projections.TryFindAggregate(typeof(TDoc), out var projection))
        {
            if (projection is MultiStreamProjection<TDoc, TId>)
            {
                throw new InvalidOperationException(
                    $"The aggregate type {typeof(TDoc).FullNameInCode()} is the subject of a multi-stream projection and cannot be used with FetchForWriting");
            }

            if (projection.Scope == AggregationScope.MultiStream)
            {
                throw new InvalidOperationException(
                    $"The aggregate type {typeof(TDoc).FullNameInCode()} is the subject of a multi-stream projection and cannot be used with FetchForWriting");
            }

            // #6033: see InlineFetchPlanner. The async plan reads the stored document as well.
            if (projection.Lifecycle == ProjectionLifecycle.Async
                && !options.CustomProjectionStorageProviders.ContainsKey(typeof(TDoc)))
            {
                if (options.Storage.FindMapping(typeof(TDoc)) is DocumentMapping { Metadata.Revision.Enabled: true })
                {
                    // Never through the identity map. The events after the snapshot are folded straight onto
                    // this document, so it has to be an instance nothing else can reach: the map would hand a
                    // second fetch the folded document, to fold the same events onto again, and would hand the
                    // first fetch a document the caller loaded, to be changed under them.
                    plan = new FetchAsyncPlan<TDoc, TId>(options.EventGraph, identity,
                        options.ResolveCorrectedDocumentStorage<TDoc, TId>(providers, DocumentTracking.None),
                        // The write cache is keyed by aggregate, and holds what the version that is served produced
                        useWriteCache: ReferenceEquals(providers, options.Providers));
                    return true;
                }
            }
        }

        plan = default;
        return false;
    }
}
