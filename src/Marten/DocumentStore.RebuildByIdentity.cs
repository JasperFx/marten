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

    // Streams, and the values of a DCB tag type in either tag storage (jasperfx#1570)
    bool IEventStore.SupportsRebuildByIdentityFor(IdentityAccessClass access)
        => access is IdentityAccessClass.SingleStream or IdentityAccessClass.Stream or IdentityAccessClass.Tag;

    // StoreOptions.Projections.DefaultRebuildStrategy, which is BySequence unless the application says otherwise
    RebuildStrategy IEventStore.DefaultRebuildStrategy => Options.Projections.DefaultRebuildStrategy;

    IRebuildByIdentitySource IEventStore.RebuildByIdentitySourceFor(IEventDatabase database)
        => new RebuildByIdentitySource(this, (MartenDatabase)database);
}
