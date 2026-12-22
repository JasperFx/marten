#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Internal.Operations;
using Marten.Internal.Storage;

namespace Marten.Internal.Sessions;

public abstract partial class DocumentSessionBase
{
    public void AssertExpectedVersion<T>(T entity, Guid version) where T : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T>();
        assertGuidConcurrencyForAssertion<T>(storage);
        queueExpectedAssertion(storage, storage.IdentityFor(entity), version, null);
    }

    public void AssertExpectedRevision<T>(T entity, long revision) where T : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T>();
        assertNumericRevisionsForAssertion<T>(storage);
        queueExpectedAssertion(storage, storage.IdentityFor(entity), null, revision);
    }

    public void AssertExpectedVersion<T>(Guid id, Guid version) where T : notnull
        => assertExpectedVersionById<T, Guid>(id, version);

    public void AssertExpectedVersion<T>(string id, Guid version) where T : notnull
        => assertExpectedVersionById<T, string>(id, version);

    public void AssertExpectedVersion<T>(long id, Guid version) where T : notnull
        => assertExpectedVersionById<T, long>(id, version);

    public void AssertExpectedVersion<T>(int id, Guid version) where T : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T>();
        if (storage is IDocumentStorage<T, int>)
        {
            assertExpectedVersionById<T, int>(id, version);
        }
        else if (storage is IDocumentStorage<T, long>)
        {
            assertExpectedVersionById<T, long>((long)id, version);
        }
        else
        {
            throw new DocumentIdTypeMismatchException(storage, typeof(int));
        }
    }

    public void AssertExpectedRevision<T>(Guid id, long revision) where T : notnull
        => assertExpectedRevisionById<T, Guid>(id, revision);

    public void AssertExpectedRevision<T>(string id, long revision) where T : notnull
        => assertExpectedRevisionById<T, string>(id, revision);

    public void AssertExpectedRevision<T>(long id, long revision) where T : notnull
        => assertExpectedRevisionById<T, long>(id, revision);

    public void AssertExpectedRevision<T>(int id, long revision) where T : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T>();
        if (storage is IDocumentStorage<T, int>)
        {
            assertExpectedRevisionById<T, int>(id, revision);
        }
        else if (storage is IDocumentStorage<T, long>)
        {
            assertExpectedRevisionById<T, long>((long)id, revision);
        }
        else
        {
            throw new DocumentIdTypeMismatchException(storage, typeof(int));
        }
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    public void AssertExpectedVersion<T>(object id, Guid version) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(id);
        var asserter = GenericFactoryCache.BuildAs<IByIdExpectedVersionAsserter>(
            typeof(ByIdExpectedVersionAsserter<>),
            id.GetType(),
            this,
            static closed => session => (IByIdExpectedVersionAsserter)Activator.CreateInstance(closed, session)!);
        asserter.AssertExpectedVersion<T>(id, version);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    public void AssertExpectedRevision<T>(object id, long revision) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(id);
        var asserter = GenericFactoryCache.BuildAs<IByIdExpectedRevisionAsserter>(
            typeof(ByIdExpectedRevisionAsserter<>),
            id.GetType(),
            this,
            static closed => session => (IByIdExpectedRevisionAsserter)Activator.CreateInstance(closed, session)!);
        asserter.AssertExpectedRevision<T>(id, revision);
    }

    private void assertExpectedVersionById<T, TId>(TId id, Guid version) where T : notnull where TId : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T, TId>();
        assertGuidConcurrencyForAssertion<T>(storage);
        queueExpectedAssertion(storage, id, version, null);
    }

    private void assertExpectedRevisionById<T, TId>(TId id, long revision) where T : notnull where TId : notnull
    {
        assertNotDisposed();
        var storage = StorageFor<T, TId>();
        assertNumericRevisionsForAssertion<T>(storage);
        queueExpectedAssertion(storage, id, null, revision);
    }

    private void queueExpectedAssertion(IDocumentStorage storage, object id, Guid? version, long? revision)
    {
        var rawId = storage.RawIdentityValue(id);
        _workTracker.Add(new ExpectedVersionAssertion(storage, id, rawId, TenantId, version, revision));
    }

    private static void assertGuidConcurrencyForAssertion<T>(IDocumentStorage storage) where T : notnull
    {
        if (!storage.UseOptimisticConcurrency)
        {
            throw new InvalidOperationException(
                $"{typeof(T).FullNameInCode()} does not use Guid optimistic concurrency, so AssertExpectedVersion cannot check a version. Enable UseOptimisticConcurrency, or call AssertExpectedRevision for a numerically revisioned type.");
        }
    }

    private static void assertNumericRevisionsForAssertion<T>(IDocumentStorage storage) where T : notnull
    {
        if (!storage.UseNumericRevisions)
        {
            throw new InvalidOperationException(
                $"{typeof(T).FullNameInCode()} does not use numeric revisions, so AssertExpectedRevision cannot check a revision. Enable UseNumericRevisions, or call AssertExpectedVersion for a Guid-versioned type.");
        }
    }

    private interface IByIdExpectedVersionAsserter
    {
        void AssertExpectedVersion<T>(object id, Guid version) where T : notnull;
    }

    private interface IByIdExpectedRevisionAsserter
    {
        void AssertExpectedRevision<T>(object id, long revision) where T : notnull;
    }

    private class ByIdExpectedVersionAsserter<TId>: IByIdExpectedVersionAsserter where TId : notnull
    {
        private readonly DocumentSessionBase _parent;

        public ByIdExpectedVersionAsserter(DocumentSessionBase parent)
        {
            _parent = parent;
        }

        public void AssertExpectedVersion<T>(object id, Guid version) where T : notnull
        {
            _parent.assertExpectedVersionById<T, TId>((TId)id, version);
        }
    }

    private class ByIdExpectedRevisionAsserter<TId>: IByIdExpectedRevisionAsserter where TId : notnull
    {
        private readonly DocumentSessionBase _parent;

        public ByIdExpectedRevisionAsserter(DocumentSessionBase parent)
        {
            _parent = parent;
        }

        public void AssertExpectedRevision<T>(object id, long revision) where T : notnull
        {
            _parent.assertExpectedRevisionById<T, TId>((TId)id, revision);
        }
    }
}
