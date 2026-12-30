#nullable enable
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Daemon.Rebuilds;
using Marten.Storage;

namespace Marten;

// marten#6518: Marten's side of rebuilding a projection by identity (jasperfx#1321)
public partial class DocumentStore
{
    bool IEventStore.SupportsRebuildByIdentity => true;

    // Streams, the values of a DCB tag type in either tag storage (jasperfx#1570), and what a slice index lists
    // (jasperfx#1571)
    bool IEventStore.SupportsRebuildByIdentityFor(IdentityAccessClass access)
        => access is IdentityAccessClass.SingleStream or IdentityAccessClass.Stream or IdentityAccessClass.Tag
            or IdentityAccessClass.SliceIndex;

    // jasperfx#1573. The two tables it needs are only there for a store with such a composite, see
    // EventGraph.RebuildsCompositesByIdentity
    bool IEventStore.SupportsRebuildByIdentityOfComposites => true;

    // StoreOptions.Projections.DefaultRebuildStrategy, which is BySequence unless the application says otherwise
    RebuildStrategy IEventStore.DefaultRebuildStrategy => Options.Projections.DefaultRebuildStrategy;

    IRebuildByIdentitySource IEventStore.RebuildByIdentitySourceFor(IEventDatabase database)
        => new RebuildByIdentitySource(this, (MartenDatabase)database);
}
