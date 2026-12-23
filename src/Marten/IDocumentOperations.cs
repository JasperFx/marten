#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Documents;
using Marten.Events;
using Marten.Internal.Operations;

namespace Marten;

/// <summary>
///     Basic storage operations for document types, but cannot initiate any actual writes
/// </summary>
/// <remarks>
///     #5216: this is the level the store-agnostic <see cref="IDocumentWriteOperations" /> binds to,
///     not <see cref="IDocumentSession" /> — enlisting into the unit of work and committing it are
///     separate concerns in JasperFx's contract too, and Marten already draws the line in the same
///     place. Every member the contract asks for already exists here with a matching signature.
/// </remarks>
public interface IDocumentOperations: IQuerySession, IStorageOperations, IDocumentWriteOperations
{
    new Marten.Events.IEventStoreOperations Events { get; }

    /// <summary>
    ///     Mark this entity for deletion upon the next call to SaveChanges()
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="entity"></param>
    void Delete<T>(T entity) where T : notnull;

    /// <summary>
    ///     Access data from another tenant and apply document or event updates to this
    ///     IDocumentSession for a separate tenant
    /// </summary>
    /// <param name="tenantId"></param>
    /// <returns></returns>
    new ITenantOperations ForTenant(string tenantId);


    /// <summary>
    ///     Mark an entity of type T with either a numeric or Guid id for deletion upon the next call to SaveChanges()
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    void Delete<T>(int id) where T : notnull;

    /// <summary>
    ///     Mark an entity of type T with either a numeric or Guid id for deletion upon the next call to SaveChanges()
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    void Delete<T>(long id) where T : notnull;

    /// <summary>
    ///     Mark an entity of type T with either a numeric or Guid id for deletion upon the next call to SaveChanges()
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    void Delete<T>(object id) where T : notnull;

    /// <summary>
    ///     Mark an entity of type T with either a numeric or Guid id for deletion upon the next call to SaveChanges()
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    void Delete<T>(Guid id) where T : notnull;

    /// <summary>
    ///     Mark an entity of type T with a string id for deletion upon the next call to SaveChanges()
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    void Delete<T>(string id) where T : notnull;

    /// <summary>
    ///     Bulk delete all documents of type T matching the expression condition
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="expression"></param>
    void DeleteWhere<T>(Expression<Func<T, bool>> expression) where T : notnull;

    /// <summary>
    ///     Delete an enumerable of potentially mixed documents
    /// </summary>
    /// <param name="documents"></param>
    void DeleteObjects(IEnumerable<object> documents);

    /// <summary>
    ///     Mark this entity for deletion upon the next call to SaveChanges(), but only if the stored Guid
    ///     version still matches <paramref name="version" /> (#6285). A different version, a missing row or a
    ///     row that is already (soft) deleted makes SaveChanges() throw <see cref="ConcurrencyException" />
    ///     and roll the unit of work back. A soft-deleted type is soft deleted, without changing its version.
    ///     <see cref="Delete{T}(T)" /> is unchanged and checks nothing.
    /// </summary>
    /// <remarks>
    ///     The document type must use Guid optimistic concurrency, or this throws
    ///     <see cref="InvalidOperationException" />. The check runs even when the session was opened with
    ///     <see cref="ConcurrencyChecks.Disabled" />. Added in 10.7 with a default body, so an implementation
    ///     outside Marten still compiles.
    /// </remarks>
    void DeleteExpectedVersion<T>(T entity, Guid version) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedVersion. Use a Marten session.");

    /// <summary>
    ///     Mark the document of type T with this id for deletion upon the next call to SaveChanges(), but only if the stored
    ///     Guid version still matches <paramref name="version" />. See <see cref="DeleteExpectedVersion{T}(T, Guid)" />.
    /// </summary>
    void DeleteExpectedVersion<T>(object id, Guid version) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedVersion. Use a Marten session.");

    /// <summary>
    ///     Mark the document of type T with this Guid id for deletion upon the next call to SaveChanges(), but only if the stored
    ///     Guid version still matches <paramref name="version" />. See <see cref="DeleteExpectedVersion{T}(T, Guid)" />.
    /// </summary>
    void DeleteExpectedVersion<T>(Guid id, Guid version) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedVersion. Use a Marten session.");

    /// <summary>
    ///     Mark the document of type T with this string id for deletion upon the next call to SaveChanges(), but only if the stored
    ///     Guid version still matches <paramref name="version" />. See <see cref="DeleteExpectedVersion{T}(T, Guid)" />.
    /// </summary>
    void DeleteExpectedVersion<T>(string id, Guid version) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedVersion. Use a Marten session.");

    /// <summary>
    ///     Mark the document of type T with this int id for deletion upon the next call to SaveChanges(), but only if the stored
    ///     Guid version still matches <paramref name="version" />. See <see cref="DeleteExpectedVersion{T}(T, Guid)" />.
    /// </summary>
    void DeleteExpectedVersion<T>(int id, Guid version) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedVersion. Use a Marten session.");

    /// <summary>
    ///     Mark the document of type T with this long id for deletion upon the next call to SaveChanges(), but only if the stored
    ///     Guid version still matches <paramref name="version" />. See <see cref="DeleteExpectedVersion{T}(T, Guid)" />.
    /// </summary>
    void DeleteExpectedVersion<T>(long id, Guid version) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedVersion. Use a Marten session.");

    /// <summary>
    ///     Mark this entity for deletion upon the next call to SaveChanges(), but only if the stored numeric
    ///     revision still equals <paramref name="revision" /> (#6285). The check is equality: a stored revision
    ///     above or below the expected one fails it. A different revision, a missing row or a row that is
    ///     already (soft) deleted makes SaveChanges() throw <see cref="ConcurrencyException" /> and roll the unit
    ///     of work back.
    /// </summary>
    /// <remarks>
    ///     The document type must use numeric revisions, or this throws <see cref="InvalidOperationException" />.
    ///     The check runs even when the session was opened with <see cref="ConcurrencyChecks.Disabled" />. Added
    ///     in 10.7 with a default body, so an implementation outside Marten still compiles.
    /// </remarks>
    void DeleteExpectedRevision<T>(T entity, long revision) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedRevision. Use a Marten session.");

    /// <summary>
    ///     Mark the document of type T with this id for deletion upon the next call to SaveChanges(), but only if the stored
    ///     numeric revision still equals <paramref name="revision" />. See <see cref="DeleteExpectedRevision{T}(T, long)" />.
    /// </summary>
    void DeleteExpectedRevision<T>(object id, long revision) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedRevision. Use a Marten session.");

    /// <summary>
    ///     Mark the document of type T with this Guid id for deletion upon the next call to SaveChanges(), but only if the stored
    ///     numeric revision still equals <paramref name="revision" />. See <see cref="DeleteExpectedRevision{T}(T, long)" />.
    /// </summary>
    void DeleteExpectedRevision<T>(Guid id, long revision) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedRevision. Use a Marten session.");

    /// <summary>
    ///     Mark the document of type T with this string id for deletion upon the next call to SaveChanges(), but only if the stored
    ///     numeric revision still equals <paramref name="revision" />. See <see cref="DeleteExpectedRevision{T}(T, long)" />.
    /// </summary>
    void DeleteExpectedRevision<T>(string id, long revision) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedRevision. Use a Marten session.");

    /// <summary>
    ///     Mark the document of type T with this int id for deletion upon the next call to SaveChanges(), but only if the stored
    ///     numeric revision still equals <paramref name="revision" />. See <see cref="DeleteExpectedRevision{T}(T, long)" />.
    /// </summary>
    void DeleteExpectedRevision<T>(int id, long revision) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedRevision. Use a Marten session.");

    /// <summary>
    ///     Mark the document of type T with this long id for deletion upon the next call to SaveChanges(), but only if the stored
    ///     numeric revision still equals <paramref name="revision" />. See <see cref="DeleteExpectedRevision{T}(T, long)" />.
    /// </summary>
    void DeleteExpectedRevision<T>(long id, long revision) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedRevision. Use a Marten session.");

    /// <summary>
    ///     Explicitly marks multiple documents as needing to be inserted or updated upon the next call to SaveChanges()
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="entity"></param>
    void Store<T>(IEnumerable<T> entities) where T : notnull;

    /// <summary>
    ///     Explicitly marks one or more documents as needing to be inserted or updated upon the next call to SaveChanges()
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="entity"></param>
    void Store<T>(params T[] entities) where T : notnull;

    /// <summary>
    ///     Explicitly marks a document as needing to be updated and supplies the
    ///     current known version for the purpose of optimistic versioning checks
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="entity"></param>
    /// <param name="version"></param>
    void UpdateExpectedVersion<T>(T entity, Guid version) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored Guid version of this document still
    ///     matches <paramref name="version"/>. The document itself is not written. A mismatch,
    ///     a missing row, or an already-deleted row throws <see cref="ConcurrencyException"/>
    ///     on SaveChanges() and rolls the unit of work back.
    /// </summary>
    /// <remarks>
    ///     The document type must use Guid optimistic concurrency. The check still runs when
    ///     the session was opened with <see cref="ConcurrencyChecks.Disabled"/>.
    /// </remarks>
    void AssertExpectedVersion<T>(T entity, Guid version) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored Guid version of the document with
    ///     this id still matches <paramref name="version"/>, without writing the document.
    /// </summary>
    void AssertExpectedVersion<T>(object id, Guid version) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored Guid version of the document with
    ///     this Guid id still matches <paramref name="version"/>, without writing the document.
    /// </summary>
    void AssertExpectedVersion<T>(Guid id, Guid version) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored Guid version of the document with
    ///     this string id still matches <paramref name="version"/>, without writing the document.
    /// </summary>
    void AssertExpectedVersion<T>(string id, Guid version) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored Guid version of the document with
    ///     this int id still matches <paramref name="version"/>, without writing the document.
    /// </summary>
    void AssertExpectedVersion<T>(int id, Guid version) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored Guid version of the document with
    ///     this long id still matches <paramref name="version"/>, without writing the document.
    /// </summary>
    void AssertExpectedVersion<T>(long id, Guid version) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored numeric revision of this document
    ///     still equals <paramref name="revision"/>. The document itself is not written. A
    ///     mismatch, a missing row, or an already-deleted row throws
    ///     <see cref="ConcurrencyException"/> on SaveChanges() and rolls the unit of work back.
    /// </summary>
    /// <remarks>
    ///     The document type must use numeric revisions. The check still runs when the session
    ///     was opened with <see cref="ConcurrencyChecks.Disabled"/>.
    /// </remarks>
    void AssertExpectedRevision<T>(T entity, long revision) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored numeric revision of the document with
    ///     this id still equals <paramref name="revision"/>, without writing the document.
    /// </summary>
    void AssertExpectedRevision<T>(object id, long revision) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored numeric revision of the document with
    ///     this Guid id still equals <paramref name="revision"/>, without writing the document.
    /// </summary>
    void AssertExpectedRevision<T>(Guid id, long revision) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored numeric revision of the document with
    ///     this string id still equals <paramref name="revision"/>, without writing the document.
    /// </summary>
    void AssertExpectedRevision<T>(string id, long revision) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored numeric revision of the document with
    ///     this int id still equals <paramref name="revision"/>, without writing the document.
    /// </summary>
    void AssertExpectedRevision<T>(int id, long revision) where T : notnull;

    /// <summary>
    ///     Register a commit-time check that the stored numeric revision of the document with
    ///     this long id still equals <paramref name="revision"/>, without writing the document.
    /// </summary>
    void AssertExpectedRevision<T>(long id, long revision) where T : notnull;

    /// <summary>
    /// Explicitly marks a document as needing to be updated and supplies the
    /// *new* revision for the purpose of optimistic versioning checks. This operation
    /// will be rejected and cause a ConcurrencyException on SaveChanges() if the revision in the database is greater or equal to the given
    /// revision
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="entity"></param>
    /// <param name="revision"></param>
    void UpdateRevision<T>(T entity, long revision) where T : notnull;

    /// <summary>
    /// Explicitly marks a document as needing to be updated and supplies the
    /// *new* revision for the purpose of optimistic versioning checks. This operation
    /// will do nothing  if the revision in the database is greater or equal to the given
    /// revision
    /// </summary>
    /// <param name="entity"></param>
    /// <param name="revision"></param>
    /// <typeparam name="T"></typeparam>
    void TryUpdateRevision<T>(T entity, long revision) where T : notnull;

    /// <summary>
    ///     Store an enumerable of potentially mixed documents
    /// </summary>
    /// <param name="documents"></param>
    void StoreObjects(IEnumerable<object> documents);

    /// <summary>
    ///     Catch all mechanism to add additional database calls to the batched
    ///     updates in SaveChanges()/SaveChangesAsync()
    /// </summary>
    /// <param name="storageOperation"></param>
    void QueueOperation(Weasel.Storage.IStorageOperation storageOperation);

    /// <summary>
    ///     Explicitly marks a document as needing to be inserted upon the next call to SaveChanges().
    ///     Will throw an exception if the document already exists
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="entity"></param>
    void Insert<T>(IEnumerable<T> entities) where T : notnull;

    /// <summary>
    ///     Explicitly marks a document as needing to be inserted upon the next call to SaveChanges().
    ///     Will throw an exception if the document already exists
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="entity"></param>
    void Insert<T>(params T[] entities) where T : notnull;

    /// <summary>
    ///     Explicitly marks a document as needing to be updated upon the next call to SaveChanges().
    ///     Will throw an exception if the document does not already exists
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="entity"></param>
    void Update<T>(IEnumerable<T> entities) where T : notnull;

    /// <summary>
    ///     Explicitly marks a document as needing to be updated upon the next call to SaveChanges().
    ///     Will throw an exception if the document does not already exists
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="entity"></param>
    void Update<T>(params T[] entities) where T : notnull;

    /// <summary>
    ///     Insert an enumerable of potentially mixed documents. Will throw exceptions
    ///     if a document overwrite is detected
    /// </summary>
    /// <param name="documents"></param>
    void InsertObjects(IEnumerable<object> documents);

    /// <summary>
    ///     Mark this entity for a "hard" deletion upon the next call to SaveChanges()
    ///     that will delete the underlying database row
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="entity"></param>
    void HardDelete<T>(T entity) where T : notnull;

    /// <summary>
    ///     Mark an entity of type T with either a numeric or Guid id for "hard" deletion upon the next call to SaveChanges()
    ///     that will delete the underlying database row
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    void HardDelete<T>(int id) where T : notnull;

    /// <summary>
    ///     Mark an entity of type T with either a numeric or Guid id for hard deletion upon the next call to SaveChanges()
    ///     that will delete the underlying database row
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    void HardDelete<T>(long id) where T : notnull;

    /// <summary>
    ///     Mark an entity of type T with either a numeric or Guid id for hard deletion upon the next call to SaveChanges()
    ///     that will delete the underlying database row
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    void HardDelete<T>(Guid id) where T : notnull;

    /// <summary>
    ///     Mark an entity of type T with a string id for hard deletion upon the next call to SaveChanges()
    ///     that will delete the underlying database row
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    void HardDelete<T>(string id) where T : notnull;

    /// <summary>
    ///     Bulk hard delete all documents of type T matching the expression condition
    ///     that will delete the underlying database rows
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="expression"></param>
    void HardDeleteWhere<T>(Expression<Func<T, bool>> expression) where T : notnull;

    /// <summary>
    ///     For soft-deleted document types, this is a one sized fits all mechanism to reverse the
    ///     soft deletion tracking
    /// </summary>
    /// <param name="expression"></param>
    /// <typeparam name="T"></typeparam>
    /// <exception cref="InvalidOperationException"></exception>
    void UndoDeleteWhere<T>(Expression<Func<T, bool>> expression) where T : notnull;


    /// <summary>
    ///     Registers a SQL command to be executed with the underlying unit of work as part of the batched command.
    ///     Use "?" placeholders to denote parameter values
    /// </summary>
    /// <param name="sql"></param>
    /// <param name="parameterValues"></param>
    void QueueSqlCommand(string sql, params object[] parameterValues);

    /// <summary>
    ///     Registers a SQL command to be executed with the underlying unit of work as part of the batched command.
    ///     Use <paramref name="placeholder"/> to specify a character that will be replaced by positional parameters.
    /// </summary>
    /// <param name="placeholder"></param>
    /// <param name="sql"></param>
    /// <param name="parameterValues"></param>
    void QueueSqlCommand(char placeholder, string sql, params object[] parameterValues);

    /// <summary>
    /// In the case of a lightweight session, this will direct Marten to opt into identity map mechanics
    /// for only the document type T. This is a micro-optimization added for the event sourcing + projections
    /// support
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void UseIdentityMapFor<T>() where T : notnull;
}
