using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Marten.Events;
using Marten.Events.Operations;
using Marten.Exceptions;
using Marten.Internal.Operations;
using Marten.Services;
using Marten.Storage;

namespace Marten.Internal;

internal class UnitOfWork: ISessionWorkTracker
{
    private readonly List<Weasel.Storage.IStorageOperation> _eventOperations = new();

    /// <summary>
    ///     #6393: <c>TombstoneStream</c> deletes, kept apart from <see cref="_eventOperations" /> so they run after
    ///     every append of the same save. The delete is queued when TombstoneStream is called, but the appends are only
    ///     queued at SaveChangesAsync, so in one list an append to the tombstoned stream ran after the delete and put
    ///     its events and DCB tags back. Polecat runs appends ahead of queued operations for the same reason.
    /// </summary>
    private readonly List<Weasel.Storage.IStorageOperation> _streamDeletions = new();

    private readonly List<Weasel.Storage.IStorageOperation> _operations = new();
    private readonly IMartenSession _parent;

    /// <summary>
    ///     #5730: every document an operation has been queued for in this unit of work, by reference. Lets
    ///     <see cref="Add" /> skip the walk over <see cref="_operations" /> that looks for an earlier
    ///     operation on the same document, which made queueing N documents O(N²). Only ever cleared alongside
    ///     <see cref="_operations" />, never pruned when an operation is ejected or purged, so a stale entry
    ///     costs at most the walk this replaces and a document can never be missing from it.
    /// </summary>
    private HashSet<object?>? _queuedDocuments;

    /// <summary>
    ///     The version each stream's pending events were prepared from by ProjectLatestForCommit(), which the commit
    ///     must still prepare them from
    /// </summary>
    private readonly Dictionary<StreamAction, long> _versionsPinnedForCommit = new();

    public UnitOfWork(IMartenSession parent)
    {
        _parent = parent;
    }

    internal UnitOfWork(IEnumerable<Weasel.Storage.IStorageOperation> operations)
    {
        _operations.AddRange(operations);

        foreach (var operation in _operations)
        {
            if (operation is IDocumentStorageOperation o)
            {
                _queuedDocuments ??= new HashSet<object?>(ReferenceEqualityComparer.Instance);
                _queuedDocuments.Add(o.Document);
            }
        }
    }

    public void Reset()
    {
        _operations.Clear();
        _eventOperations.Clear();
        _streamDeletions.Clear();
        _queuedDocuments?.Clear();
        Streams.Clear();
        _versionsPinnedForCommit.Clear();
        ForgetSaveOperations();
    }

    public void PinVersionForCommit(StreamAction stream, long version)
    {
        _versionsPinnedForCommit[stream] = version;
    }

    public void AssertVersionsPinnedForCommitAreUnchanged()
    {
        if (_versionsPinnedForCommit.Count == 0) return;

        foreach (var (stream, pinned) in _versionsPinnedForCommit)
        {
            // An ejected stream is no longer part of this commit
            if (!Streams.Contains(stream)) continue;

            var current = stream.ActionType == StreamActionType.Start ? 0 : stream.ExpectedVersionOnServer;
            if (current != pinned)
            {
                throw new InvalidStreamOperationException(
                    $"The expected version of stream '{(object?)stream.Key ?? stream.Id}' changed from {pinned} to " +
                    $"{current?.ToString() ?? "none"} after ProjectLatestForCommit(), by fetching it for writing again or " +
                    "appending with a new expected version, so the aggregate it returned no longer matches this commit. " +
                    "Call ProjectLatestForCommit() again after the last change to the stream.");
            }
        }
    }

    /// <summary>
    ///     #6491: the operations <c>SaveChangesAsync</c> queued for itself while it processed the pending streams, so
    ///     a failed save can take them back out
    /// </summary>
    private List<Weasel.Storage.IStorageOperation>? _queuedBySave;

    private bool _trackingSaveOperations;

    /// <summary>
    ///     #6491: from here until <see cref="StopTrackingSaveOperations" />, every queued operation is one the save
    ///     derives from the pending streams: event appends, tag writes, the DCB check and inline projection writes.
    /// </summary>
    public void StartTrackingSaveOperations()
    {
        _queuedBySave = new List<Weasel.Storage.IStorageOperation>();
        _trackingSaveOperations = true;
    }

    public void StopTrackingSaveOperations()
    {
        _trackingSaveOperations = false;
    }

    /// <summary>
    ///     #6491: a save that failed takes out the operations it queued for itself, and keeps the streams and whatever
    ///     the application queued. The next <c>SaveChangesAsync</c> on the session derives them from the streams
    ///     again, so each is sent once. They used to go out next to the ones the failed save had left behind, which
    ///     stored a plain append twice and made a started stream collide with itself.
    /// </summary>
    public void DiscardSaveOperations()
    {
        var queued = _queuedBySave;
        ForgetSaveOperations();
        if (queued == null || queued.Count == 0) return;

        var discarded = new HashSet<Weasel.Storage.IStorageOperation>(queued, ReferenceEqualityComparer.Instance);
        _eventOperations.RemoveAll(discarded.Contains);
        _streamDeletions.RemoveAll(discarded.Contains);
        _operations.RemoveAll(discarded.Contains);
    }

    /// <summary>
    ///     #6491: a save that committed has nothing to take back
    /// </summary>
    public void ForgetSaveOperations()
    {
        _queuedBySave = null;
        _trackingSaveOperations = false;
    }

    public void Add(Weasel.Storage.IStorageOperation operation)
    {
        if (_trackingSaveOperations) _queuedBySave?.Add(operation);

        if (operation is IDocumentStorageOperation o)
        {
            _queuedDocuments ??= new HashSet<object?>(ReferenceEqualityComparer.Instance);

            // #5730: only a document seen before can have an earlier operation to replace
            if (!_queuedDocuments.Add(o.Document))
            {
                removeOperationsFor(o.Document);
            }
        }

        if (operation is DeleteStreamOperation)
        {
            _streamDeletions.Add(operation);
        }
        else if (operation.DocumentType == typeof(IEvent))
        {
            _eventOperations.Add(operation);
        }
        else
        {
            _operations.Add(operation);
        }
    }

    // Kept out of Add so the lambda's closure is only allocated when there is something to remove
    private void removeOperationsFor(object? document)
    {
        _operations.RemoveAll(x => x is IDocumentStorageOperation op && op.Document == document);
    }

    public IReadOnlyList<Weasel.Storage.IStorageOperation> AllOperations
    {
        get
        {
            if (_streamDeletions.Count == 0)
            {
                if (_eventOperations.Count == 0) return _operations;
                if (_operations.Count == 0) return _eventOperations;
            }

            var combined = new List<Weasel.Storage.IStorageOperation>(
                _eventOperations.Count + _streamDeletions.Count + _operations.Count);
            combined.AddRange(_eventOperations);
            combined.AddRange(_streamDeletions);
            combined.AddRange(_operations);
            return combined;
        }
    }

    public void Sort(StoreOptions options)
    {
        if (shouldSort(options, out var comparer))
        {
            // Must use a stable sort to preserve insertion order for operations
            // on the same document type (required for self-referencing foreign keys)
            var sorted = _operations.OrderBy(f => f, comparer).ToList();
            _operations.Clear();
            _operations.AddRange(sorted);
        }
    }


    IEnumerable<IDeletion> IUnitOfWork.Deletions()
    {
        return deletions();
    }

    IEnumerable<IDeletion> IUnitOfWork.DeletionsFor<T>()
    {
        return deletions().Where(x => x.DocumentType.CanBeCastTo<T>());
    }

    IEnumerable<IDeletion> IUnitOfWork.DeletionsFor(Type documentType)
    {
        return deletions().Where(x => x.DocumentType.CanBeCastTo(documentType));
    }

    /// <summary>
    ///     #6285: a version-checked delete (weasel#962) reads its RETURNING row back, so it is not an
    ///     <see cref="IDeletion" /> (a no-data call); it is reported as one here, so listeners, PendingChanges
    ///     and the change set still see it.
    /// </summary>
    private IEnumerable<IDeletion> deletions()
    {
        foreach (var operation in _operations)
        {
            if (operation is IDeletion deletion)
            {
                yield return deletion;
            }
            else if (operation is Weasel.Storage.IVersionCheckedDeletion checkedDeletion)
            {
                yield return new VersionCheckedDeletionReport(checkedDeletion);
            }
        }
    }

    IEnumerable<object> IUnitOfWork.Updates()
    {
        var fromTrackers = _parent.ChangeTrackers
            .Where(x => x.DetectChanges(_parent, out var _)).Select(x => x.Document);

        return _operations
            .OfType<IDocumentStorageOperation>()
            .Where(x => x.Role() == OperationRole.Update || x.Role() == OperationRole.Upsert)
            .Select(x => x.Document).Union(fromTrackers);
    }

    IEnumerable<object> IUnitOfWork.Inserts()
    {
        return _operations
            .OfType<IDocumentStorageOperation>()
            .Where(x => x.Role() == OperationRole.Insert)
            .Select(x => x.Document);
    }

    IEnumerable<T> IUnitOfWork.UpdatesFor<T>()
    {
        var fromTrackers = _parent.ChangeTrackers
            .Where(x => x.Document.GetType().CanBeCastTo<T>())
            .Where(x => x.DetectChanges(_parent, out var _))
            .Select(x => x.Document).OfType<T>();

        return _operations
            .OfType<IDocumentStorageOperation>()
            .Where(x => x.Role() == OperationRole.Update || x.Role() == OperationRole.Upsert)
            .Select(x => x.Document)
            .OfType<T>()
            .Concat(fromTrackers)
            .Distinct();
    }

    IEnumerable<T> IUnitOfWork.InsertsFor<T>()
    {
        return _operations
            .OfType<IDocumentStorageOperation>()
            .Where(x => x.Role() == OperationRole.Insert)
            .Select(x => x.Document)
            .OfType<T>();
    }

    IEnumerable<T> IUnitOfWork.AllChangedFor<T>()
    {
        var fromTrackers = _parent.ChangeTrackers
            .Where(x => x.Document.GetType().CanBeCastTo<T>())
            .Where(x => x.DetectChanges(_parent, out var _))
            .Select(x => x.Document).OfType<T>();


        return _operations
            .OfType<IDocumentStorageOperation>()
            .Select(x => x.Document)
            .OfType<T>()
            .Concat(fromTrackers)
            .Distinct();
    }

    public List<StreamAction> Streams { get; } = new();

    IList<StreamAction> IUnitOfWork.Streams()
    {
        return Streams;
    }

    // #4821 INC-4: the public IUnitOfWork surface reports the neutral Weasel.Storage operation
    // type — the closed-shape operations moved to Weasel.Storage and no longer implement the
    // Marten-derived interface.
    IEnumerable<Weasel.Storage.IStorageOperation> IUnitOfWork.Operations()
    {
        return _operations;
    }

    IEnumerable<Weasel.Storage.IStorageOperation> IUnitOfWork.OperationsFor<T>()
    {
        return _operations.Where(x => x.DocumentType.CanBeCastTo<T>());
    }

    IEnumerable<Weasel.Storage.IStorageOperation> IUnitOfWork.OperationsFor(Type documentType)
    {
        return _operations.Where(x => x.DocumentType.CanBeCastTo(documentType));
    }

    IEnumerable<object> IChangeSet.Updated => _operations.OfType<IDocumentStorageOperation>()
        .Where(x => x.Role() == OperationRole.Update || x.Role() == OperationRole.Upsert).Select(x => x.Document);

    IEnumerable<object> IChangeSet.Inserted => _operations.OfType<IDocumentStorageOperation>()
        .Where(x => x.Role() == OperationRole.Insert).Select(x => x.Document);

    IEnumerable<IDeletion> IChangeSet.Deleted => deletions();

    IEnumerable<IEvent> IChangeSet.GetEvents()
    {
        return Streams.SelectMany(x => x.Events);
    }

    IEnumerable<StreamAction> IChangeSet.GetStreams()
    {
        return Streams;
    }

    public IChangeSet Clone()
    {
        var clone = new UnitOfWork(_operations);
        clone.Streams.AddRange(Streams);

        return clone;
    }

    public void Eject<T>(T document) where T: notnull
    {
        var operations = operationsFor(typeof(T));
        var matching = operations.OfType<IDocumentStorageOperation>().Where(x => ReferenceEquals(document, x.Document))
            .ToArray();

        foreach (var operation in matching) _operations.Remove(operation);
    }

    public void EjectAllOfType(Type type)
    {
        var operations = operationsFor(type);
        var matching = operations.OfType<IDocumentStorageOperation>().ToArray();

        foreach (var operation in matching) _operations.Remove(operation);
    }

    public bool HasOutstandingWork()
    {
        return _operations.Any() || Streams.Any(x => x.Events.Count > 0 || x.AlwaysEnforceConsistency) || _eventOperations.Any() ||
               _streamDeletions.Any();
    }

    public void EjectAll()
    {
        _operations.Clear();
        _eventOperations.Clear();
        _streamDeletions.Clear();
        _queuedDocuments?.Clear();
        Streams.Clear();
        _versionsPinnedForCommit.Clear();
        ForgetSaveOperations();
    }

    public void PurgeOperations<T, TId>(TId id) where T : notnull where TId : notnull
    {
        // Match both the codegen-style StorageOperation<T, TId> base (still
        // used by some non-document operations) and the closed-shape
        // operations that expose their id via IIdentifiedOperation<T, TId>.
        _operations.RemoveAll(op =>
            (op is StorageOperation<T, TId> storage && storage.Id.Equals(id))
            || (op is IIdentifiedOperation<T, TId> typed && typed.Id.Equals(id)));
    }

    public bool TryFindStream(string streamKey, string? tenantId, [NotNullWhen(true)]out StreamAction? stream)
    {
        stream = Streams
            .FirstOrDefault(x => x.Key == streamKey && (tenantId == null || x.TenantId == tenantId));

        return stream != null;
    }

    public bool TryFindStream(Guid streamId, string? tenantId, [NotNullWhen(true)]out StreamAction? stream)
    {
        stream = Streams
            .FirstOrDefault(x => x.Id == streamId && (tenantId == null || x.TenantId == tenantId));

        return stream != null;
    }

    private bool shouldSort(StoreOptions options, [NotNullWhen(true)]out IComparer<Weasel.Storage.IStorageOperation>? comparer)
    {
        comparer = null;
        if (_operations.Count <= 1)
        {
            return false;
        }

        // #5730: one pass, and nothing allocated until a second document type turns up. A unit of work
        // touching a single document type -- the common case -- cannot need ordering, so it is answered
        // without the four LINQ iterators, the Distinct set and the array this used to build on every save.
        Type? firstType = null;
        List<Type>? distinctTypes = null;
        foreach (var operation in _operations)
        {
            if (operation.Role() == OperationRole.Other) continue;

            var documentType = operation.DocumentType;
            if (documentType == null || documentType == typeof(StorageFeatures)) continue;

            if (firstType == null)
            {
                firstType = documentType;
            }
            else if (documentType != firstType)
            {
                distinctTypes ??= [firstType];
                if (!distinctTypes.Contains(documentType)) distinctTypes.Add(documentType);
            }
        }

        if (distinctTypes == null) return false;

        var rawTypes = distinctTypes.ToArray();

        var hasRelationship = rawTypes.Any(x => options.Storage.GetTypeDependencies(x).Intersect(rawTypes).Any());

        if (!hasRelationship) return false;

        var types = rawTypes
            .TopologicalSort(type => options.Storage.GetTypeDependencies(type)).ToArray();

        if (_operations.Any(x => x is IDeletion or Weasel.Storage.IVersionCheckedDeletion))
        {
            comparer = new StorageOperationWithDeletionsComparer(types);
        }
        else
        {
            comparer = new StorageOperationByTypeComparer(types);
        }

        return true;
    }

    private IEnumerable<Weasel.Storage.IStorageOperation> operationsFor(Type documentType)
    {
        return _operations.Where(x => x.DocumentType == documentType);
    }

    private class StorageOperationWithDeletionsComparer: IComparer<Weasel.Storage.IStorageOperation>
    {
        private readonly Type[] _topologicallyOrderedTypes;

        public StorageOperationWithDeletionsComparer(Type[] topologicallyOrderedTypes)
        {
            _topologicallyOrderedTypes = topologicallyOrderedTypes;
        }

        public int Compare(Weasel.Storage.IStorageOperation? x, Weasel.Storage.IStorageOperation? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x?.DocumentType == null || y?.DocumentType == null)
            {
                return 0;
            }

            // Maintain order if same document type and same operation
            if (x.DocumentType == y.DocumentType && x.GetType() == y.GetType())
            {
                return 0;
            }

            var xIndex = FindIndex(x);
            var yIndex = FindIndex(y);

            var xIsDelete = x is IDeletion or Weasel.Storage.IVersionCheckedDeletion;
            var yIsDelete = y is IDeletion or Weasel.Storage.IVersionCheckedDeletion;

            if (xIsDelete != yIsDelete)
            {
                // Arbitrary order if one is a delete but the other is not, because this will force the sorting
                // to try and compare these documents against others and fall in to the below checks.
                return yIsDelete ? 1 : -1;
            }

            if (xIsDelete)
            {
                // Both are deletes, so we need reverse topological order to inserts, updates and upserts
                return yIndex.CompareTo(xIndex);
            }

            // Both are inserts, updates or upserts so topological
            return xIndex.CompareTo(yIndex);
        }

        private int FindIndex(Weasel.Storage.IStorageOperation x)
        {
            // Will loop through up the inheritance chain until reaches the end or the index is found, used
            // to handle inheritance as topologically sorted array may not have the subclasses listed
            var documentType = x.DocumentType;
            var index = 0;

            do
            {
                index = Array.IndexOf(_topologicallyOrderedTypes, documentType);
                documentType = documentType.BaseType;
            } while (index == -1 && documentType != null);

            return index;
        }
    }

    private class StorageOperationByTypeComparer: IComparer<Weasel.Storage.IStorageOperation>
    {
        private readonly Type[] _topologicallyOrderedTypes;

        public StorageOperationByTypeComparer(Type[] topologicallyOrderedTypes)
        {
            _topologicallyOrderedTypes = topologicallyOrderedTypes;
        }

        public int Compare(Weasel.Storage.IStorageOperation? x, Weasel.Storage.IStorageOperation? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x?.DocumentType == null || y?.DocumentType == null)
            {
                return 0;
            }

            if (x.DocumentType == y.DocumentType)
            {
                return 0;
            }

            var xIndex = FindIndex(x);
            var yIndex = FindIndex(y);

            return xIndex.CompareTo(yIndex);
        }

        private int FindIndex(Weasel.Storage.IStorageOperation x)
        {
            // Will loop through up the inheritance chain until reaches the end or the index is found, used
            // to handle inheritance as topologically sorted array may not have the subclasses listed
            var documentType = x.DocumentType;
            var index = 0;

            do
            {
                index = Array.IndexOf(_topologicallyOrderedTypes, documentType);
                documentType = documentType.BaseType;
            } while (index == -1 && documentType != null);

            return index;
        }
    }
}

/// <summary>
///     #6285: presents a version-checked delete (weasel#962) as an <see cref="IDeletion" /> for
///     <see cref="IChangeSet.Deleted" /> and the pending-changes API. It is a report only: it is never added to a
///     batch, so its command is empty and it reads nothing.
/// </summary>
internal sealed class VersionCheckedDeletionReport: IDeletion
{
    public VersionCheckedDeletionReport(Weasel.Storage.IVersionCheckedDeletion deletion)
    {
        DocumentType = deletion.DocumentType;
        Document = deletion.Document!;
        Id = deletion.Id;
    }

    public Type DocumentType { get; }

    public object Document { get; set; }

    public object Id { get; set; }

    public OperationRole Role() => OperationRole.Deletion;

    public void ConfigureCommand(Weasel.Core.ICommandBuilder builder, IStorageSession session)
    {
    }

    public System.Threading.Tasks.Task PostprocessAsync(System.Data.Common.DbDataReader reader,
        IList<Exception> exceptions, System.Threading.CancellationToken token)
        => System.Threading.Tasks.Task.CompletedTask;
}
