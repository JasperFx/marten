#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections.Switchovers;
using Marten.Events.Daemon.Switchover;
using Marten.Storage;

namespace Marten;

public partial class DocumentStore
{
    /// <summary>
    ///     marten#6519: set on a store that the agents of a projection's copy use. Its sessions, and every session nested in
    ///     or made from them, store the documents of that projection in the tables of the copy.
    /// </summary>
    internal CopyTables? CopyTables { get; private set; }

    // A copy's store only: gives the copy the partitions that the live tables got since. Once, before its first batch
    private Func<CancellationToken, Task<int>>? _addMissingPartitions;
    private ImHashMap<string, ProjectionCopyStorage> _copyStorages = ImHashMap<string, ProjectionCopyStorage>.Empty;

    bool IEventStore.SupportsProjectionSwitchovers => Options.Projections.EnableSwitchover;

    IProjectionCopyStorage IEventStore.ProjectionCopyStorageFor(IEventDatabase database) => CopyStorageFor(database);

    internal ProjectionCopyStorage CopyStorageFor(IEventDatabase database)
    {
        if (!Options.Projections.EnableSwitchover)
        {
            throw new InvalidOperationException("The switchover of projections is turned off. Turn it on with opts.Projections.EnableSwitchover.");
        }

        var identifier = ((MartenDatabase)database).Identifier;
        if (_copyStorages.TryFind(identifier, out var storage)) return storage;

        // Two at once make no difference, only one is kept
        _copyStorages = _copyStorages.AddOrUpdate(identifier, new ProjectionCopyStorage(this, (MartenDatabase)database));
        return _copyStorages.TryFind(identifier, out storage) ? storage : new ProjectionCopyStorage(this, (MartenDatabase)database);
    }

    IEventStore<IDocumentOperations, IQuerySession> IEventStore<IDocumentOperations, IQuerySession>.StoreForCopy(IEventDatabase database, ProjectionCopyRecord copy)
        => CopyStorageFor(database).StoreFor(copy);

    private async ValueTask addMissingPartitionsOnceAsync(CancellationToken token)
    {
        if (_addMissingPartitions is not { } add) return;

        await add(token).ConfigureAwait(false);
        _addMissingPartitions = null;
    }

    /// <summary>
    ///     The same store, with the same options, databases and events, that reads and writes the documents of one projection
    ///     in the tables of a copy. Compiled queries keep the SQL they were planned with, so it has its own.
    /// </summary>
    internal DocumentStore UsingCopyTables(CopyTables tables, Func<CancellationToken, Task<int>>? addMissingPartitions = null)
    {
        var copy = (DocumentStore)MemberwiseClone();
        copy.CopyTables = tables;
        copy._addMissingPartitions = addMissingPartitions;
        copy._lightweightCompiledQueries = new CompiledQueryCollection(DocumentTracking.None, copy);
        copy._identityMapCompiledQueries = new CompiledQueryCollection(DocumentTracking.IdentityOnly, copy);
        copy._dirtyTrackedCompiledQueries = new CompiledQueryCollection(DocumentTracking.DirtyTracking, copy);
        copy._queryOnlyCompiledQueries = new CompiledQueryCollection(DocumentTracking.QueryOnly, copy);
        return copy;
    }
}
