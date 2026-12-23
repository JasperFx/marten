#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.MultiTenancy;
using Marten.Schema;

namespace Marten.Storage;

public class CompositeDocumentCleaner: IDocumentCleaner
{
    private readonly ITenancy _tenancy;
    private readonly StoreOptions _options;

    public CompositeDocumentCleaner(ITenancy tenancy, StoreOptions options)
    {
        _tenancy = tenancy;
        _options = options;
    }

    public Task DeleteAllDocumentsAsync(CancellationToken ct = default)
    {
        return applyToAll(d => d.DeleteAllDocumentsAsync(ct));
    }

    public Task DeleteDocumentsByTypeAsync(Type documentType, CancellationToken ct = default)
    {
        return applyToAll(d => d.DeleteDocumentsByTypeAsync(documentType, ct));
    }

    public Task DeleteDocumentsExceptAsync(CancellationToken ct, params Type[] documentTypes)
    {
        return applyToAll(d => d.DeleteDocumentsExceptAsync(ct, documentTypes));
    }

    public Task CompletelyRemoveAsync(Type documentType, CancellationToken ct = default)
    {
        return applyToAll(d => d.CompletelyRemoveAsync(documentType, ct));
    }

    public async Task CompletelyRemoveAllAsync(CancellationToken ct = default)
    {
        await applyToAll(d => d.CompletelyRemoveAllAsync(ct)).ConfigureAwait(false);

        // #6420: a master database is not one of the databases above, and keeps its tenants. A store without documents
        // or events has no projection versions
        if (_tenancy is ITenancyWithMasterDatabase)
        {
            await new ProjectionRolloutStorage(_options).ClearAsync(ct).ConfigureAwait(false);
        }
    }

    public Task DeleteAllEventDataAsync(CancellationToken ct = default)
    {
        return applyToAll(d => d.DeleteAllEventDataAsync(ct));
    }

    public async Task DeleteSingleEventStreamAsync(Guid streamId, string? tenantId = null,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty())
        {
            // #6087: every database, and done. Going on to look up a tenant for the empty id failed in a store
            // with no default tenant, after the delete had already run.
            await applyToAll(d => d.DeleteSingleEventStreamAsync(streamId, tenantId, ct)).ConfigureAwait(false);
            return;
        }

        tenantId = _options.TenantIdStyle.MaybeCorrectTenantId(tenantId);

        var tenant = await _tenancy.GetTenantAsync(tenantId).ConfigureAwait(false);
        await tenant.Database.DeleteSingleEventStreamAsync(streamId, tenantId, ct).ConfigureAwait(false);
    }

    public async Task DeleteSingleEventStreamAsync(string streamId, string? tenantId = null,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty())
        {
            // #6087: every database, and done. Going on to look up a tenant for the empty id failed in a store
            // with no default tenant, after the delete had already run.
            await applyToAll(d => d.DeleteSingleEventStreamAsync(streamId, tenantId, ct)).ConfigureAwait(false);
            return;
        }

        tenantId = _options.TenantIdStyle.MaybeCorrectTenantId(tenantId);

        var tenant = await _tenancy.GetTenantAsync(tenantId).ConfigureAwait(false);
        await tenant.Database.DeleteSingleEventStreamAsync(streamId, tenantId, ct).ConfigureAwait(false);
    }

    private async Task applyToAll(Func<IMartenDatabase, Task> func)
    {
        var databases = await _tenancy.BuildDatabases().ConfigureAwait(false);
        foreach (var database in databases.OfType<IMartenDatabase>()) await func(database).ConfigureAwait(false);
    }
}
