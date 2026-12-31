#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Events.Aggregation;
using Marten.Events.Dcb;
using Marten.Internal.Storage;
using Marten.Storage;

using Marten.Services;

namespace Marten.Internal.Sessions;

internal class NestedTenantSession: DocumentSessionBase, ITenantOperations
{
    private readonly DocumentSessionBase _parent;

    internal NestedTenantSession(DocumentSessionBase parent, Tenant tenant): base((DocumentStore)parent.DocumentStore,
        parent.SessionOptions, parent.ConnectionLifetime, parent._workTracker, tenant)
    {
        Listeners.AddRange(parent.Listeners);
        _parent = parent;
        ReadGuard = parent.ReadGuard;

        // #6469: one connection, and one transaction, for the root session and every ForTenant() view of it
        UseConnectionLifetimeOf(parent);

        // #4801 — Under conjoined tenancy the same id maps to a different document per
        // tenant, so tenant-blind identity/version state keyed only by id would return or
        // assert one tenant's state for another tenant. Only share the parent's identity
        // map and version tracker when this nested session targets the parent's own tenant
        // (so ForTenant(sameTenant) stays consistent with direct session access); otherwise
        // keep the base session's fresh, tenant-isolated state. ForTenant caches one nested
        // session per tenant, so that state persists across repeated ForTenant(tenant) calls.
        if (tenant.TenantId == parent.TenantId)
        {
            ItemMap = parent.ItemMap;
            Versions = parent.Versions;
        }
    }

    public IDocumentSession Parent => _parent;

    // One unit of work, one commit, so one write-back (jasperfx#1050). The cache keys carry the tenant.
    internal override JasperFx.Events.Fetching.AggregateWriteCacheSession AggregateWriteCache =>
        _parent.AggregateWriteCache;

    internal override void OnAggregateCommitted(Action<IChangeSet> advance) => _parent.OnAggregateCommitted(advance);

    // #6472: the root session owns the save, so it is the one that takes these out again when the commit fails
    internal override void OnAggregateProjectedIntoIdentityMap(Action eject) =>
        _parent.OnAggregateProjectedIntoIdentityMap(eject);

    // #6473: under single-tenanted events the tenant id names nothing, so one stream's aggregate is the root's
    internal override DocumentSessionBase AggregateIdentityMapSession =>
        Options.Events.TenancyStyle == TenancyStyle.Single && ReferenceEquals(Database, _parent.Database)
            ? _parent.AggregateIdentityMapSession
            : this;

    // #6484: the parent saves, so the parent queues the boundary check. The rows carry this session's tenant.
    internal override void CaptureDcbBoundary(IReadOnlyList<DcbTagVersionEntry> rows, DcbBoundaryRead? read = null)
        => _parent.CaptureDcbBoundary(rows, read);

    // #4801 — Eject from THIS nested session's own identity map (and any dirty tracker),
    // not the parent's. The map is no longer shared with the parent, so delegating the
    // eject to the parent would leave this tenant's cached instance in place. Calling
    // RemoveDirtyTracker is a harmless no-op when the parent is not dirty-tracking.
    protected internal override void ejectById<T>(long id)
    {
        ejectFromThisSession<T>(id);
    }

    protected internal override void ejectById<T>(int id)
    {
        ejectFromThisSession<T>(id);
    }

    protected internal override void ejectById<T>(Guid id)
    {
        ejectFromThisSession<T>(id);
    }

    protected internal override void ejectById<T>(string id)
    {
        ejectFromThisSession<T>(id);
    }

    private void ejectFromThisSession<T>(object id) where T : notnull
    {
        var storage = StorageFor<T>();
        storage.EjectById(this, id);
        storage.RemoveDirtyTracker(this, id);
    }

    protected internal override void processChangeTrackers()
    {
        _parent.processChangeTrackers();
    }

    protected internal override void resetDirtyChecking()
    {
        _parent.resetDirtyChecking();
    }

    protected internal override IDocumentStorage<T> selectStorage<T>(DocumentProvider<T> provider)
    {
        var storage = _parent.selectStorage(provider);
        this.ShareTenantNeutralStateWith(_parent, storage);
        return storage;
    }

    internal override void ShareTenantNeutralStateFor<T>(IDocumentStorage<T> storage) =>
        this.ShareTenantNeutralStateWith(_parent, storage);

    public override void Dispose()
    {
        // NOTHING
    }

    public override ValueTask DisposeAsync()
    {
        // Do nothing!
        return ValueTask.CompletedTask;
    }

    internal override ValueTask<IMessageBatch> StartMessageBatch()
    {
        return Parent.As<DocumentSessionBase>().StartMessageBatch();
    }
}
