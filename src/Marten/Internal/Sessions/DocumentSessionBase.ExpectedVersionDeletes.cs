#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Internal.Operations;
using Marten.Internal.Storage;
using Marten.Metadata;

namespace Marten.Internal.Sessions;

public abstract partial class DocumentSessionBase
{
    public void DeleteExpectedVersion<T>(T entity, Guid version) where T : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T>();
        assertGuidConcurrency<T>(storage);

        purgeOperationsFor(storage, entity);

        var id = storage.IdentityFor(entity);
        queueExpectedDeletion(storage, id, entity, version, null);

        if (entity is ISoftDeleted { Deleted: false } softDeleted)
        {
            softDeleted.Deleted = true;
            softDeleted.DeletedAt = DateTimeOffset.UtcNow;
        }

        storage.Eject(this, entity);
        ChangeTrackers.RemoveAll(x =>
            x.Document is T t && storage.IdentityFor(entity)!.Equals(storage.IdentityFor(t)));
    }

    public void DeleteExpectedRevision<T>(T entity, long revision) where T : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T>();
        assertNumericRevisions<T>(storage);

        purgeOperationsFor(storage, entity);

        var id = storage.IdentityFor(entity);
        queueExpectedDeletion(storage, id, entity, null, revision);

        if (entity is ISoftDeleted { Deleted: false } softDeleted)
        {
            softDeleted.Deleted = true;
            softDeleted.DeletedAt = DateTimeOffset.UtcNow;
        }

        storage.Eject(this, entity);
        ChangeTrackers.RemoveAll(x =>
            x.Document is T t && storage.IdentityFor(entity)!.Equals(storage.IdentityFor(t)));
    }

    public void DeleteExpectedVersion<T>(Guid id, Guid version) where T : notnull
        => deleteExpectedVersionById<T, Guid>(id, version);

    public void DeleteExpectedVersion<T>(string id, Guid version) where T : notnull
        => deleteExpectedVersionById<T, string>(id, version);

    public void DeleteExpectedVersion<T>(long id, Guid version) where T : notnull
        => deleteExpectedVersionById<T, long>(id, version);

    public void DeleteExpectedVersion<T>(int id, Guid version) where T : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T>();
        if (storage is IDocumentStorage<T, int>)
        {
            deleteExpectedVersionById<T, int>(id, version);
        }
        else if (storage is IDocumentStorage<T, long>)
        {
            deleteExpectedVersionById<T, long>((long)id, version);
        }
        else
        {
            throw new DocumentIdTypeMismatchException(storage, typeof(int));
        }
    }

    public void DeleteExpectedRevision<T>(Guid id, long revision) where T : notnull
        => deleteExpectedRevisionById<T, Guid>(id, revision);

    public void DeleteExpectedRevision<T>(string id, long revision) where T : notnull
        => deleteExpectedRevisionById<T, string>(id, revision);

    public void DeleteExpectedRevision<T>(long id, long revision) where T : notnull
        => deleteExpectedRevisionById<T, long>(id, revision);

    public void DeleteExpectedRevision<T>(int id, long revision) where T : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T>();
        if (storage is IDocumentStorage<T, int>)
        {
            deleteExpectedRevisionById<T, int>(id, revision);
        }
        else if (storage is IDocumentStorage<T, long>)
        {
            deleteExpectedRevisionById<T, long>((long)id, revision);
        }
        else
        {
            throw new DocumentIdTypeMismatchException(storage, typeof(int));
        }
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    public void DeleteExpectedVersion<T>(object id, Guid version) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(id);
        var deleter = GenericFactoryCache.BuildAs<IByIdExpectedVersionDeleter>(
            typeof(ByIdExpectedVersionDeleter<>),
            id.GetType(),
            this,
            static closed => session => (IByIdExpectedVersionDeleter)Activator.CreateInstance(closed, session)!);
        deleter.DeleteExpectedVersion<T>(id, version);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    public void DeleteExpectedRevision<T>(object id, long revision) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(id);
        var deleter = GenericFactoryCache.BuildAs<IByIdExpectedRevisionDeleter>(
            typeof(ByIdExpectedRevisionDeleter<>),
            id.GetType(),
            this,
            static closed => session => (IByIdExpectedRevisionDeleter)Activator.CreateInstance(closed, session)!);
        deleter.DeleteExpectedRevision<T>(id, revision);
    }

    private void deleteExpectedVersionById<T, TId>(TId id, Guid version) where T : notnull where TId : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T, TId>();
        assertGuidConcurrency<T>(storage);
        _workTracker.PurgeOperations<T, TId>(id);
        queueExpectedDeletion(storage, id, null, version, null);
        ejectDeletedId(storage, id);
    }

    private void deleteExpectedRevisionById<T, TId>(TId id, long revision) where T : notnull where TId : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T, TId>();
        assertNumericRevisions<T>(storage);
        _workTracker.PurgeOperations<T, TId>(id);
        queueExpectedDeletion(storage, id, null, null, revision);
        ejectDeletedId(storage, id);
    }

    private void ejectDeletedId<T, TId>(IDocumentStorage<T, TId> storage, TId id)
        where T : notnull where TId : notnull
    {
        switch (TrackingMode)
        {
            case DocumentTracking.IdentityOnly:
                storage.EjectById(this, id);
                break;

            case DocumentTracking.DirtyTracking:
                storage.EjectById(this, id);
                storage.RemoveDirtyTracker(this, id);
                break;
        }
    }

    private void queueExpectedDeletion(IDocumentStorage storage, object id, object? document, Guid? version,
        long? revision)
    {
        var rawId = storage.RawIdentityValue(id);
        _workTracker.Add(new ExpectedVersionDeletion(storage, id, rawId, TenantId, document, version, revision));
    }

    private static void assertGuidConcurrency<T>(IDocumentStorage storage) where T : notnull
    {
        if (!storage.UseOptimisticConcurrency)
        {
            throw new InvalidOperationException(
                $"{typeof(T).FullNameInCode()} does not use Guid optimistic concurrency, so DeleteExpectedVersion cannot check a version. Enable UseOptimisticConcurrency, or call DeleteExpectedRevision for a numerically revisioned type.");
        }
    }

    private static void assertNumericRevisions<T>(IDocumentStorage storage) where T : notnull
    {
        if (!storage.UseNumericRevisions)
        {
            throw new InvalidOperationException(
                $"{typeof(T).FullNameInCode()} does not use numeric revisions, so DeleteExpectedRevision cannot check a revision. Enable UseNumericRevisions, or call DeleteExpectedVersion for a Guid-versioned type.");
        }
    }

    private void purgeOperationsFor<T>(IDocumentStorage<T> storage, T entity) where T : notnull
    {
        if (storage is IDocumentStorage<T, Guid> g) _workTracker.PurgeOperations<T, Guid>(g.Identity(entity));
        if (storage is IDocumentStorage<T, string> s) _workTracker.PurgeOperations<T, string>(s.Identity(entity));
        if (storage is IDocumentStorage<T, int> i) _workTracker.PurgeOperations<T, int>(i.Identity(entity));
        if (storage is IDocumentStorage<T, long> l) _workTracker.PurgeOperations<T, long>(l.Identity(entity));
    }

    private interface IByIdExpectedVersionDeleter
    {
        void DeleteExpectedVersion<T>(object id, Guid version) where T : notnull;
    }

    private interface IByIdExpectedRevisionDeleter
    {
        void DeleteExpectedRevision<T>(object id, long revision) where T : notnull;
    }

    private class ByIdExpectedVersionDeleter<TId>: IByIdExpectedVersionDeleter where TId : notnull
    {
        private readonly DocumentSessionBase _parent;

        public ByIdExpectedVersionDeleter(DocumentSessionBase parent)
        {
            _parent = parent;
        }

        public void DeleteExpectedVersion<T>(object id, Guid version) where T : notnull
        {
            _parent.deleteExpectedVersionById<T, TId>((TId)id, version);
        }
    }

    private class ByIdExpectedRevisionDeleter<TId>: IByIdExpectedRevisionDeleter where TId : notnull
    {
        private readonly DocumentSessionBase _parent;

        public ByIdExpectedRevisionDeleter(DocumentSessionBase parent)
        {
            _parent = parent;
        }

        public void DeleteExpectedRevision<T>(object id, long revision) where T : notnull
        {
            _parent.deleteExpectedRevisionById<T, TId>((TId)id, revision);
        }
    }
}
