#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events.Daemon;
using Marten.Services;
using Marten.Storage;

namespace Marten;

public partial class DocumentStore
{
    // #6521: the projection itself writes a flat table, or a member of a composite does
    internal bool WritesFlatTable(string projectionName)
    {
        return findProjection(projectionName) is { } source && StoreWideRebuild.FlatTablesOf(source).Any();
    }

    // #6521: the exception for a rebuild of one tenant that cannot be done, or null when it can
    internal NotSupportedException? RefusalForOneTenant(string projectionName, string tenantId)
    {
        return findProjection(projectionName) is { } source &&
               StoreWideRebuild.FlatTablesOf(source).FirstOrDefault() is { } flatTable
            ? StoreWideRebuild.RefuseOneTenant(source.Name, tenantId, flatTable)
            : null;
    }

    private IProjectionSource<IDocumentOperations, IQuerySession>? findProjection(string projectionName)
    {
        return Options.Projections.All.FirstOrDefault(x => x.Name.EqualsIgnoreCase(projectionName));
    }

    /// <summary>
    ///     #6521: the teardown before a store-wide rebuild that goes tenant by tenant. The flat tables are emptied
    ///     as a whole, and the progress and the other data of every tenant go in the same transaction, so that no
    ///     tenant is left with progress over rows that are gone.
    /// </summary>
    internal async Task TeardownFlatTablesForAllTenantsAsync(MartenDatabase database, string projectionName,
        IReadOnlyList<string> tenantIds, CancellationToken token)
    {
        var source = findProjection(projectionName) ?? throw new ArgumentOutOfRangeException(nameof(projectionName));

        await database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var sessionOptions = SessionOptions.ForDatabase(database);
        sessionOptions.AllowAnyTenant = true;
        await using var session = LightweightSession(sessionOptions);

        foreach (var flatTable in StoreWideRebuild.FlatTablesOf(source))
        {
            teardownProjectionStorage(flatTable, session);
        }

        foreach (var tenantId in tenantIds)
        {
            queueTeardownForTenant(source, session, tenantId);
        }

        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    ///     #6521: the functions the registered flat table projections were written through before Marten 10.8, by
    ///     the names those versions gave them
    /// </summary>
    internal IReadOnlyList<FlatTableFunction> UnusedFlatTableFunctions()
    {
        return Options.Projections.All
            .SelectMany(StoreWideRebuild.FlatTablesOf)
            .SelectMany(projection => projection.LegacyUpsertFunctions(Events)
                .Select(x => new FlatTableFunction(x.Schema, x.Name, projection.Table.Identifier.Name)))
            .Distinct()
            .ToList();
    }
}
