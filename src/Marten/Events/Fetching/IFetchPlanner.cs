using System.Diagnostics.CodeAnalysis;
using JasperFx.Events.Aggregation;
using Marten.Internal.Storage;

namespace Marten.Events.Fetching;

public interface IFetchPlanner
{
    bool TryMatch<TDoc, TId>(IEventIdentityStrategy<TId> identity,
        StoreOptions options, [NotNullWhen(true)] out IAggregateFetchPlan<TDoc, TId>? plan) where TDoc : class where TId : notnull;

    /// <summary>
    ///     The same choice for a session that reads documents from <paramref name="providers" /> rather than from the
    ///     store's own document storage, because it uses the new version of a projection that keeps its prior version.
    ///     A planner whose plan reads the stored document has to take its storage from there.
    /// </summary>
    bool TryMatch<TDoc, TId>(IEventIdentityStrategy<TId> identity, StoreOptions options, IProviderGraph providers,
        [NotNullWhen(true)] out IAggregateFetchPlan<TDoc, TId>? plan) where TDoc : class where TId : notnull
        => TryMatch(identity, options, out plan);
}
