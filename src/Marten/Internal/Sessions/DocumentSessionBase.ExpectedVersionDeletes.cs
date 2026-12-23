#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Internal.Storage;
using Marten.Metadata;
using Weasel.Storage;

namespace Marten.Internal.Sessions;

/// <summary>
///     #6285: deletes that succeed only while the document is still at the Guid version or numeric revision the
///     caller expects. Weasel builds, binds and checks the statement (weasel#962, through
///     <c>IDocumentStorage&lt;T, TId&gt;.DeleteForIdExpectedVersion</c> / <c>DeleteForIdExpectedRevision</c>);
///     Marten supplies the table's columns in <c>MartenClosedShapeStorageRules</c>. The existing
///     <c>Delete()</c> and <c>HardDelete()</c> are untouched.
/// </summary>
public abstract partial class DocumentSessionBase
{
    public void DeleteExpectedVersion<T>(T entity, Guid version) where T : notnull
        => deleteEntityExpected(entity, ExpectedVersionKind.GuidVersion, version, 0);

    public void DeleteExpectedRevision<T>(T entity, long revision) where T : notnull
        => deleteEntityExpected(entity, ExpectedVersionKind.NumericRevision, Guid.Empty, revision);

    public void DeleteExpectedVersion<T>(Guid id, Guid version) where T : notnull
        => queueExpectedDeletion<T, Guid>(id, ExpectedVersionKind.GuidVersion, version, 0);

    public void DeleteExpectedVersion<T>(string id, Guid version) where T : notnull
        => queueExpectedDeletion<T, string>(id, ExpectedVersionKind.GuidVersion, version, 0);

    public void DeleteExpectedVersion<T>(long id, Guid version) where T : notnull
        => queueExpectedDeletion<T, long>(id, ExpectedVersionKind.GuidVersion, version, 0);

    public void DeleteExpectedVersion<T>(int id, Guid version) where T : notnull
        => queueExpectedDeletionForInt<T>(id, ExpectedVersionKind.GuidVersion, version, 0);

    public void DeleteExpectedVersion<T>(object id, Guid version) where T : notnull
        => expectedDeleterFor(id).Queue<T>(id, ExpectedVersionKind.GuidVersion, version, 0);

    public void DeleteExpectedRevision<T>(Guid id, long revision) where T : notnull
        => queueExpectedDeletion<T, Guid>(id, ExpectedVersionKind.NumericRevision, Guid.Empty, revision);

    public void DeleteExpectedRevision<T>(string id, long revision) where T : notnull
        => queueExpectedDeletion<T, string>(id, ExpectedVersionKind.NumericRevision, Guid.Empty, revision);

    public void DeleteExpectedRevision<T>(long id, long revision) where T : notnull
        => queueExpectedDeletion<T, long>(id, ExpectedVersionKind.NumericRevision, Guid.Empty, revision);

    public void DeleteExpectedRevision<T>(int id, long revision) where T : notnull
        => queueExpectedDeletionForInt<T>(id, ExpectedVersionKind.NumericRevision, Guid.Empty, revision);

    public void DeleteExpectedRevision<T>(object id, long revision) where T : notnull
        => expectedDeleterFor(id).Queue<T>(id, ExpectedVersionKind.NumericRevision, Guid.Empty, revision);

    private void deleteEntityExpected<T>(T entity, ExpectedVersionKind kind, Guid version, long revision)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        assertNotDisposed();

        var storage = StorageFor<T>();
        assertConcurrencyMode<T>(storage, kind);

        var id = storage.IdentityFor(entity);
        var deletion = expectedDeleterFor(id).Queue<T>(id, kind, version, revision);
        deletion.Document = entity;

        // The same bookkeeping as Delete(entity), #6313 included: an already-deleted document keeps its DeletedAt
        if (entity is ISoftDeleted { Deleted: false } softDeleted)
        {
            softDeleted.Deleted = true;
            softDeleted.DeletedAt = DateTimeOffset.UtcNow;
        }

        storage.Eject(this, entity);
        ChangeTrackers.RemoveAll(x => x.Document is T t && id.Equals(storage.IdentityFor(t)));
    }

    private void queueExpectedDeletionForInt<T>(int id, ExpectedVersionKind kind, Guid version, long revision)
        where T : notnull
    {
        assertNotDisposed();

        // Delete<T>(int) accepts a long-identified type too
        var storage = StorageFor<T>();
        if (storage is IDocumentStorage<T, int>)
        {
            queueExpectedDeletion<T, int>(id, kind, version, revision);
        }
        else if (storage is IDocumentStorage<T, long>)
        {
            queueExpectedDeletion<T, long>(id, kind, version, revision);
        }
        else
        {
            throw new DocumentIdTypeMismatchException(storage, typeof(int));
        }
    }

    private IVersionCheckedDeletion queueExpectedDeletion<T, TId>(TId id, ExpectedVersionKind kind, Guid version,
        long revision) where T : notnull where TId : notnull
    {
        assertNotDisposed();

        var storage = StorageFor<T, TId>();
        assertConcurrencyMode<T>(storage, kind);

        // The check is explicit, so it runs whatever the session's ConcurrencyChecks say
        var deletion = kind == ExpectedVersionKind.GuidVersion
            ? storage.DeleteForIdExpectedVersion(id, version, TenantId)
            : storage.DeleteForIdExpectedRevision(id, revision, TenantId);

        _workTracker.PurgeOperations<T, TId>(id);
        _workTracker.Add(deletion);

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

        return deletion;
    }

    /// <summary>
    ///     Name the method in the message, as the storage's own refusal cannot: it is shared by every store.
    /// </summary>
    private static void assertConcurrencyMode<T>(IDocumentStorage storage, ExpectedVersionKind kind) where T : notnull
    {
        if (kind == ExpectedVersionKind.GuidVersion && !storage.UseOptimisticConcurrency)
        {
            throw new InvalidOperationException(
                $"{typeof(T).FullNameInCode()} does not use Guid optimistic concurrency, so DeleteExpectedVersion cannot check a version. Enable UseOptimisticConcurrency, or call DeleteExpectedRevision for a numerically revisioned type.");
        }

        if (kind == ExpectedVersionKind.NumericRevision && !storage.UseNumericRevisions)
        {
            throw new InvalidOperationException(
                $"{typeof(T).FullNameInCode()} does not use numeric revisions, so DeleteExpectedRevision cannot check a revision. Enable UseNumericRevisions, or call DeleteExpectedVersion for a Guid-versioned type.");
        }
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / Activator.CreateInstance to close ExpectedDeleter<TId> over the id's runtime type, the same delegate-cached factory Delete<T>(object) uses (#4373). AOT consumers call the typed overloads.")]
    private IExpectedDeleter expectedDeleterFor(object id)
    {
        ArgumentNullException.ThrowIfNull(id);

        return GenericFactoryCache.BuildAs<IExpectedDeleter>(
            typeof(ExpectedDeleter<>),
            id.GetType(),
            this,
            static closed => session => (IExpectedDeleter)Activator.CreateInstance(closed, session)!);
    }

    private interface IExpectedDeleter
    {
        IVersionCheckedDeletion Queue<T>(object id, ExpectedVersionKind kind, Guid version, long revision)
            where T : notnull;
    }

    private sealed class ExpectedDeleter<TId>: IExpectedDeleter where TId : notnull
    {
        private readonly DocumentSessionBase _parent;

        public ExpectedDeleter(DocumentSessionBase parent)
        {
            _parent = parent;
        }

        public IVersionCheckedDeletion Queue<T>(object id, ExpectedVersionKind kind, Guid version, long revision)
            where T : notnull
            => _parent.queueExpectedDeletion<T, TId>((TId)id, kind, version, revision);
    }
}
