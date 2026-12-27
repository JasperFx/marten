---
description: "Protect Marten documents from conflicting updates with Guid versions or numeric revisions."
---

# Optimistic Concurrency

Marten allows you to opt into enforcing offline optimistic concurrency checks against documents that you are attempting to persist. You would use this feature if you're concerned 
about a document in your current session having been modified by another session since you originally loaded the document or issued a command against a now
obsolete version of the original document.

Martin Fowler's [PEAA](http://martinfowler.com/eaaCatalog/) [defines](http://martinfowler.com/eaaCatalog/optimisticOfflineLock.html) offline optimistic concurrency as:

> Prevents conflicts between concurrent business transactions by detecting a conflict and rolling back the transaction.

Marten has two mechanisms for applying optimistic versioning to documents:

1. The original optimistic concurrency protection that uses a `Guid` as the Marten assigned version
2. "Revisioned" documents that use an integer version tracked by Marten to designate the current version of the document

Note that these two modes are exclusionary and cannot be combined.

::: tip
Optimistic concurrency or the newer revisioned documents are both "opt in" feature in Marten meaning that this is not
enabled by default -- with the exception case being that all projected aggregation documents are automatically marked
as being revisioned
:::

## Guid Versioned Optimistic Concurrency

In Marten's case, you have to explicitly opt into optimistic versioning for each document type. You can do that with either an attribute on your document type like so:

<!-- snippet: sample_useoptimisticconcurrencyattribute -->
<a id='snippet-sample_useoptimisticconcurrencyattribute'></a>
```cs
[UseOptimisticConcurrency]
public class CoffeeShop: Shop
{
    // Guess where I'm at as I code this?
    public string Name { get; set; } = "Starbucks";

    public ICollection<Guid> Employees { get; set; } = new List<Guid>();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Concurrency/optimistic_concurrency.cs#L827-L837' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_useoptimisticconcurrencyattribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or by using Marten's configuration API to do it programmatically:

<!-- snippet: sample_configuring-optimistic-concurrency -->
<a id='snippet-sample_configuring-optimistic-concurrency'></a>
```cs
var store = DocumentStore.For(_ =>
{
    // Adds optimistic concurrency checking to Issue
    _.Schema.For<Issue>().UseOptimisticConcurrency(true);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Concurrency/optimistic_concurrency.cs#L36-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring-optimistic-concurrency' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Once optimistic concurrency is turned on for a document type, a session will now only be able to update a document if the document has been unchanged in the database since it was initially loaded.

To demonstrate the failure case, consider the following  acceptance test from Marten's codebase:

<!-- snippet: sample_update_with_stale_version_standard -->
<a id='snippet-sample_update_with_stale_version_standard'></a>
```cs
[Fact]
public async Task update_with_stale_version_standard()
{
    var doc1 = new CoffeeShop();
    using (var session = theStore.LightweightSession())
    {
        session.Store(doc1);
        await session.SaveChangesAsync();
    }

    var session1 = theStore.DirtyTrackedSession();
    var session2 = theStore.DirtyTrackedSession();

    var session1Copy = await session1.LoadAsync<CoffeeShop>(doc1.Id);
    var session2Copy = await session2.LoadAsync<CoffeeShop>(doc1.Id);

    try
    {
        session1Copy.Name = "Mozart's";
        session2Copy.Name = "Dominican Joe's";

        // Should go through just fine
        await session2.SaveChangesAsync();

        var ex = await Should.ThrowAsync<ConcurrencyException>(async () =>
        {
            await session1.SaveChangesAsync();
        });

        ex.Message.ShouldBe(JasperFx.ExceptionHelpLink.AppendTo($"Optimistic concurrency check failed for {typeof(Shop).FullName} #{doc1.Id}", JasperFx.ExceptionHelpLink.JasperFxErrorReference + "concurrency-exception"));
    }
    finally
    {
        session1.Dispose();
        session2.Dispose();
    }

    await using var query = theStore.QuerySession();
    (await query.LoadAsync<CoffeeShop>(doc1.Id)).Name.ShouldBe("Dominican Joe's");
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Concurrency/optimistic_concurrency.cs#L128-L170' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_update_with_stale_version_standard' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When one document fails the check, `SaveChangesAsync()` throws `ConcurrencyException` and nothing in the batch is
committed. When several fail, it throws an `AggregateException` containing one `ConcurrencyException` per document.

### Applying It to Every Document Type {#optimistic-concurrency-for-all-documents}

To turn on `Guid` versioned optimistic concurrency for all document types, use a policy:

<!-- snippet: sample_all_documents_enforce_optimistic_concurrency -->
<a id='snippet-sample_all_documents_enforce_optimistic_concurrency'></a>
```cs
opts.Policies.AllDocumentsEnforceOptimisticConcurrency();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Concurrency/optimistic_concurrency_policy_samples.cs#L26-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_all_documents_enforce_optimistic_concurrency' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Documents built by a projection are the exception and keep their numeric revisions. A document type that implements
`IRevisioned` can't be combined with this policy, and Marten throws `InvalidDocumentException` when you use it.

### Reading the Version a Session Knows {#reading-the-version-a-session-knows}

`VersionFor()` returns the version that the session is tracking for a document, without a query:

<!-- snippet: sample_version_for -->
<a id='snippet-sample_version_for'></a>
```cs
var loaded = await session.LoadAsync<User>(user.Id);

// The version this session loaded, with no trip to the database
Guid? version = session.VersionFor(loaded);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Concurrency/optimistic_concurrency_policy_samples.cs#L39-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_version_for' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It returns `null` for a document that the session hasn't loaded or stored, and in a query session, which doesn't track
versions. Use `MetadataForAsync()` to read the current version from the database.

### Supplying the Expected Version

The sample above relies on the session remembering the version each document was loaded at. When the version comes
from somewhere else, for example a client that sent back the version it read earlier, pass it to
`IDocumentOperations.UpdateExpectedVersion()` along with the document:

<!-- snippet: sample_docs_update_expected_version -->
<a id='snippet-sample_docs_update_expected_version'></a>
```cs
await using var session = store.LightweightSession();

shop.Name = "Mozart's";

// Typically the version came back to you from a client, an ETag for example,
// or from session.MetadataForAsync(shop) when the document was loaded
session.UpdateExpectedVersion(shop, versionTheClientLoaded);

// Throws ConcurrencyException if mt_version is no longer versionTheClientLoaded
await session.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/DocumentApiDocsSamples.cs#L145-L158' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_docs_update_expected_version' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The document is written as an upsert with that version as the expected one, and `SaveChangesAsync()` throws
`ConcurrencyException` if the stored `mt_version` is anything else. You can read a document's current version with
`session.MetadataForAsync(doc)`, whose `CurrentVersion` holds it.

### Deleting with an Expected Version <Badge type="tip" text="10.7" />

`Delete()` and `HardDelete()` keep their behavior: they remove the row, or mark it deleted, without checking
`mt_version`. To delete a document only while it is still at the version or revision you read, call
`DeleteExpectedVersion()` for a Guid-versioned type or `DeleteExpectedRevision()` for a numerically revisioned one,
with the document or its id:

```cs
session.DeleteExpectedVersion(shop, versionTheClientLoaded);
session.DeleteExpectedRevision<Order>(orderId, revisionTheClientLoaded);
await session.SaveChangesAsync();
```

`SaveChangesAsync()` throws `ConcurrencyException` and rolls the whole unit of work back when:

- the stored version or revision is different. A revision has to be **equal** to the expected one; a newer or an
  older revision both fail;
- the document does not exist;
- the document is already deleted. On a soft-deleted type the delete is a soft delete, so deleting the same version
  twice fails the second time.

A soft delete sets `mt_deleted` and `mt_deleted_at` and leaves the version alone. On a conjoined multi-tenanted type
only the session's tenant's row can match. The check runs even in a session opened with
`ConcurrencyChecks.Disabled`, and calling either method on a type that does not use that concurrency mode throws
`InvalidOperationException`.

### Asserting an Expected Version without Writing

When a command reads document A to decide whether it may change document B, register A's observed version
with `AssertExpectedVersion()` or `AssertExpectedRevision()`. `SaveChangesAsync()` checks that value in the
same transaction and throws `ConcurrencyException` if A has changed or been deleted. A successful check
leaves A's version and last-modified timestamp unchanged.

```cs
session.AssertExpectedVersion(documentA, versionTheCommandRead);
session.Store(documentB);
await session.SaveChangesAsync();
```

## Using IVersioned

Marten has an `IVersioned` marker interface. If your document type implements this interface as shown below:

<!-- snippet: sample_myversioneddoc -->
<a id='snippet-sample_myversioneddoc'></a>
```cs
public class MyVersionedDoc: IVersioned
{
    public Guid Id { get; set; }
    public Guid Version { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Metadata/metadata_marker_interfaces.cs#L121-L129' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_myversioneddoc' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Your document type will have the optimistic concurrency checks applied to updates _when_ the current version is given to Marten. Moreover, the current version
will always be written to the `IVersioned.Version` property when the document is modified or loaded by Marten. This makes `IVersioned` an easy strategy to track
the current version of documents in web applications.

## Numeric Revisioned Documents

::: info
This feature was originally introduced to help support asynchronous projection aggregations through the `FetchForWriting()` API. The 
behavior is slightly different than the older Guid-based optimistic concurrency option 
:::

Documents can be marked with numeric revisions that can be used to enforce
optimistic concurrency. In this approach, Marten is saving an integer value for the current document revision in the `mt_version`
field. As in the older `Guid` versioned approach, you also have the option to track the current revision on the documents themselves by
designating a public property or field on the document type as the "Version" (the recommended idiom is to just call it `Version`).

You can opt into this behavior on a document by document basis by using the fluent interface
like this:

<!-- snippet: sample_usenumericrevisions_fluent_interface -->
<a id='snippet-sample_usenumericrevisions_fluent_interface'></a>
```cs
using var store = DocumentStore.For(opts =>
{
    opts.Connection("some connection string");

    // Enable numeric document revisioning through the
    // fluent interface
    opts.Schema.For<Incident>().UseNumericRevisions(true);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/RevisionedDocuments.cs#L13-L24' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_usenumericrevisions_fluent_interface' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

or by implementing the `IRevisioned` interface in a document type:

<!-- snippet: sample_versioned_reservation -->
<a id='snippet-sample_versioned_reservation'></a>
```cs
// By implementing the IRevisioned
// interface, we're telling Marten to
// use numeric revisioning with this
// document type and keep the version number
// on the Version property
public class Reservation: IRevisioned
{
    public Guid Id { get; set; }

    // other properties

    public int Version { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/RevisionedDocuments.cs#L90-L106' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_versioned_reservation' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

or finally by adding the `[Version]` attribute to a public member on the document type to opt into the 
`UseNumericRevisions` behavior on the parent type with the decorated member being tracked as the version number as
shown in this sample:

<!-- snippet: sample_versioned_order -->
<a id='snippet-sample_versioned_order'></a>
```cs
public class Order
{
    public Guid Id { get; set; }

    // Marking a long as the "version"
    // of the document, and making Marten
    // opt this document into the numeric revisioning
    [Version]
    public long Version { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/RevisionedDocuments.cs#L75-L88' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_versioned_order' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
If using the `IRevisioned` or `ILongVersioned` interface, or by mapping another property to the revision metadata, Marten will pass the
revision number from the document itself such that `IDocumentSession.Store()` is essentially `IDocumentSession.UpdateRevision(entity, entity.Version)`:

- A **non-zero** revision is the revision you are asking the document to _become_. It is accepted only when it is strictly
  greater than the revision currently stored, and the document lands at exactly that revision (so it may skip ahead, say from 3 to 10).
  Otherwise `SaveChangesAsync()` throws a `ConcurrencyException`. On a brand-new document the row is created at exactly that revision.
- A revision of **0** is the "auto" sentinel: no concurrency check, and the stored revision is simply incremented (a new document starts at 1).

This is the same contract Polecat and Fisher implement.
:::

::: warning
Marten writes the new revision back onto the document after `SaveChangesAsync()`, so a document you just loaded or saved
carries the revision that is _already stored_. Calling `Store()` on it again unchanged asks for that same revision, which is
not greater than itself, and is refused with a `ConcurrencyException`. To move a loaded document forward, either name the next
revision with `UpdateRevision(doc, doc.Version + 1)` (or by incrementing `Version` before `Store()`), or set `Version = 0` to
opt out of the check and let Marten assign the next revision. Before Marten 10 `Store()` ignored the document's revision
entirely, which let a stale writer silently overwrite a newer revision.
:::

::: tip `IRevisioned` (int) vs `ILongVersioned` (long)
`IRevisioned.Version` is an `int` — the right choice for an ordinary per-document revision counter. For documents projected from a `MultiStreamProjection` whose `Version` is the global **event sequence number**, the value can exceed `Int32.MaxValue`; implement `ILongVersioned` (with a `long Version`) instead. Both opt the document into numeric revisioning; the only difference is the column type and member width: `IRevisioned` stores its version in an `integer` (`mt_version`) column, while `ILongVersioned` uses a `bigint` column. A `MultiStreamProjection`-derived document that implements `IRevisioned` (int) will overflow on the `bigint → int` read once its version exceeds `Int32` — use `ILongVersioned` for those.
:::

::: warning A document cannot use both flavors
Guid optimistic concurrency and numeric revisioning both store their value in the same physical
`mt_version` column, so a document type can only have one of them. Marten throws an
`InvalidDocumentException` at bootstrap if a mapping ends up with both enabled, rather than letting
it reach the database as DDL with two `mt_version` columns.

The two ways to trip this are worth knowing, because neither reads as "I asked for both":

- Calling `UseOptimisticConcurrency(true)` on a type that already has numeric revisions — because it
  implements `IRevisioned`/`ILongVersioned`, carries a `[Version]` member, or is an
  aggregate-projection target (Marten forces numeric revisions on those). Fluent configuration runs
  after those policies and layers on top of them rather than replacing them.
- Calling `UseNumericRevisions(true)` and then `UseOptimisticConcurrency(true)` on the same type.

Remove the call for the flavor you do not want. Aggregate-projection targets always use numeric
revisions and cannot opt into `UseOptimisticConcurrency`.
:::

And here's an attempt to explain the usage and behavior:

<!-- snippet: sample_using_numeric_revisioning -->
<a id='snippet-sample_using_numeric_revisioning'></a>
```cs
public static async Task try_revisioning(IDocumentSession session, Reservation reservation)
{
    // This will create a new document with Version = 1
    session.Insert(reservation);

    // "Store" is an upsert. A Version of 0 is the "auto" sentinel:
    // an all new document lands at Version = 1, and an existing
    // document just gets the next revision, with no concurrency check
    reservation.Version = 0;
    session.Store(reservation);

    // A non-zero Version is the revision you are asking the document
    // to *become*, so this Store() is UpdateRevision(reservation, 5).
    // It is rejected with a ConcurrencyException when SaveChanges() is
    // called unless 5 is strictly greater than the stored revision, and
    // the document lands at exactly 5. Re-storing a loaded document that
    // still carries the revision it was loaded with is therefore refused
    reservation.Version = 5;
    session.Store(reservation);

    // *This* operation will enforce the optimistic concurrency
    // The supplied revision number should be the *new* revision number,
    // but will be rejected with a ConcurrencyException when SaveChanges() is
    // called if the version
    // in the database is equal or greater than the supplied revision
    session.UpdateRevision(reservation, 3);

    // This operation will update the document if the supplied revision
    // number is greater than the known database version when
    // SaveChanges() is called, but will do nothing if the known database
    // version is equal to or greater than the supplied revision
    session.TryUpdateRevision(reservation, 3);

    // Any checks happen only here
    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/RevisionedDocuments.cs#L27-L66' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_numeric_revisioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Not sure why you'd do this on purpose, but you can happily supply a version to `UpdateRevision()` or `TryUpdateRevision()`
that is not the current version + 1 as long as that supplied version is greater than the current version, Marten will persist
the document with that new version. This was done purposely to support projected aggregations in the event sourcing functionality.
:::

## Turning Off the Checks for One Session

Both mechanisms can be switched off for a single session, which is useful for an administrative fix-up or a data
migration that is supposed to win regardless of what is in the database. Open the session with
`SessionOptions.ConcurrencyChecks` set to `ConcurrencyChecks.Disabled` (the default is `Enabled`).
`IDocumentSession.Concurrency` reports the setting a session was opened with:

<!-- snippet: sample_docs_disable_concurrency_checks_for_a_session -->
<a id='snippet-sample_docs_disable_concurrency_checks_for_a_session'></a>
```cs
await using var session = store.LightweightSession(new SessionOptions
{
    ConcurrencyChecks = ConcurrencyChecks.Disabled
});

// IDocumentSession.Concurrency reports what the session was opened with
Console.WriteLine(session.Concurrency); // Disabled

// Overwrites the stored document, whatever version or revision it is at now
session.Store(shop);
await session.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/DocumentApiDocsSamples.cs#L125-L139' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_docs_disable_concurrency_checks_for_a_session' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In a session like that:

- `Store()` overwrites the stored document without checking its Guid version or its numeric revision.
- `Update()` skips the Guid version check.
- In a dirty-tracked session, changes to loaded documents are written the same way, without a check.
- A check you ask for explicitly still runs. `UpdateExpectedVersion()` with a stale version still throws
  `ConcurrencyException`, and `UpdateRevision()` still checks the revision you pass.
