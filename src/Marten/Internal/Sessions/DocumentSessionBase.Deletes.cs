#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Internal.Storage;
using Marten.Linq.SqlGeneration;
using Marten.Metadata;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Internal.Sessions;

[UnconditionalSuppressMessage("Trimming", "IL2067",
    Justification = "Class-level: parameter receives a DAM-annotated Type from a reflective lookup whose source type is preserved at the StoreOptions / projection-registration boundary.")]
public abstract partial class DocumentSessionBase
{
    public void Delete<T>(T entity) where T : notnull
    {
        assertNotDisposed();
        var documentStorage = StorageFor<T>();

        if (documentStorage is IDocumentStorage<T, Guid> g) _workTracker.PurgeOperations<T, Guid>(g.Identity(entity));
        if (documentStorage is IDocumentStorage<T, string> s) _workTracker.PurgeOperations<T, string>(s.Identity(entity));
        if (documentStorage is IDocumentStorage<T, int> i) _workTracker.PurgeOperations<T, int>(i.Identity(entity));
        if (documentStorage is IDocumentStorage<T, long> l) _workTracker.PurgeOperations<T, long>(l.Identity(entity));

        var deletion = documentStorage.DeleteForDocument(entity, TenantId);
        _workTracker.Add(deletion);

        // #6313: a soft delete of a document that is already deleted is a no-op in the database (the statement
        // skips rows with mt_deleted = true), so it leaves the in-memory DeletedAt alone too, rather than the
        // object disagreeing with the row.
        if (entity is ISoftDeleted { Deleted: false } softDeleted)
        {
            softDeleted.Deleted = true;
            softDeleted.DeletedAt = DateTimeOffset.UtcNow;
        }

        documentStorage.Eject(this, entity);

        ChangeTrackers.RemoveAll(x => x.Document is T t && documentStorage.IdentityFor(entity).Equals(documentStorage.IdentityFor(t)));
    }

    public void Delete<T>(int id) where T : notnull
    {
        assertNotDisposed();

        var storage = StorageFor<T>();

        if (storage is IDocumentStorage<T, int> i)
        {
            _workTracker.Add(i.DeleteForId(id, TenantId));

            _workTracker.PurgeOperations<T, int>(id);
            ejectById<T>(id);
        }
        else if (storage is IDocumentStorage<T, long> l)
        {
            _workTracker.Add(l.DeleteForId(id, TenantId));

            _workTracker.PurgeOperations<T, long>(id);
            ejectById<T>((long)id);
        }
        else
        {
            throw new DocumentIdTypeMismatchException(storage, typeof(int));
        }
    }

    public void Delete<T>(long id) where T : notnull
    {
        assertNotDisposed();
        var deletion = StorageFor<T, long>().DeleteForId(id, TenantId);
        _workTracker.Add(deletion);

        _workTracker.PurgeOperations<T, long>(id);
        ejectById<T>(id);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    public void Delete<T>(object id) where T : notnull
    {
        // 9.0 (#4373): delegate-cached factory keyed on id.GetType().
        var deleter = GenericFactoryCache.BuildAs<IByIdDeleter>(
            typeof(ByIdDeleter<>),
            id.GetType(),
            this,
            static closed => session => (IByIdDeleter)Activator.CreateInstance(closed, session)!);
        deleter.Delete<T>(id);
    }

    private interface IByIdDeleter
    {
        void Delete<T>(object id) where T : notnull;
    }

    private class ByIdDeleter<TId>: IByIdDeleter where TId : notnull
    {
        private readonly DocumentSessionBase _parent;

        public ByIdDeleter(DocumentSessionBase parent)
        {
            _parent = parent;
        }

        public void Delete<T>(object id) where T : notnull
        {
            var typed = (TId)id;

            _parent.assertNotDisposed();
            var documentStorage = _parent.StorageFor<T, TId>();
            var deletion = documentStorage.DeleteForId(typed, _parent.TenantId);
            _parent._workTracker.PurgeOperations<T, TId>(typed);
            _parent._workTracker.Add(deletion);

            switch (_parent.TrackingMode)
            {
                case DocumentTracking.IdentityOnly:
                    documentStorage.EjectById(_parent, typed);
                    break;

                case DocumentTracking.DirtyTracking:
                    documentStorage.EjectById(_parent, typed);
                    documentStorage.RemoveDirtyTracker(_parent, id);
                    break;
            }
        }
    }

    public void Delete<T>(Guid id) where T : notnull
    {
        assertNotDisposed();
        var deletion = StorageFor<T, Guid>().DeleteForId(id, TenantId);
        _workTracker.PurgeOperations<T, Guid>(id);
        _workTracker.Add(deletion);

        ejectById<T>(id);
    }

    public void Delete<T>(string id) where T : notnull
    {
        assertNotDisposed();

        var deletion = StorageFor<T, string>().DeleteForId(id, TenantId);
        _workTracker.Add(deletion);

        _workTracker.PurgeOperations<T, string>(id);
        ejectById<T>(id);
    }

    public void DeleteWhere<T>(Expression<Func<T, bool>> expression) where T : notnull
    {
        assertNotDisposed();

        var documentStorage = StorageFor<T>();
        var deletion = new Deletion(documentStorage, documentStorage.DeleteFragment);
        deletion.ApplyFiltering(this, expression);

        _workTracker.Add(deletion);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    public void DeleteObjects(IEnumerable<object> documents)
    {
        assertNotDisposed();

        var documentsGroupedByType = documents
            .Where(x => x != null)
            .GroupBy(x => x.GetType());

        foreach (var group in documentsGroupedByType)
        {
            // 9.0 (#4373): delegate-cached factory keyed on document type.
            var handler = GenericFactoryCache.BuildAs<IObjectHandler>(
                typeof(DeleteHandler<>),
                group.Key,
                static closed => () => (IObjectHandler)Activator.CreateInstance(closed)!);
            handler.Execute(this, group);
        }
    }
}
