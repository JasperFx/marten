using System;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Services;
using System.Linq;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Concurrency;

/// <summary>
/// #6285: DeleteExpectedVersion / DeleteExpectedRevision check the stored version at commit
/// and throw ConcurrencyException on mismatch, while ordinary Delete stays unchecked.
/// </summary>
public class delete_expected_version: OneOffConfigurationsContext
{
    public class VersionedDoc
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class SoftVersionedDoc
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class RevisionedDoc: IRevisioned
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public int Version { get; set; }
    }

    public class PlainDoc
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class StringVersionedDoc
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    public class TenantedVersionedDoc
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
    }

    private DocumentStore VersionedStore()
        => StoreOptions(opts =>
        {
            opts.Schema.For<VersionedDoc>().UseOptimisticConcurrency(true);
            opts.Schema.For<SoftVersionedDoc>().UseOptimisticConcurrency(true).SoftDeleted();
            opts.Schema.For<RevisionedDoc>().UseNumericRevisions(true);
            opts.Schema.For<StringVersionedDoc>().UseOptimisticConcurrency(true);
            opts.Schema.For<TenantedVersionedDoc>().UseOptimisticConcurrency(true).MultiTenanted();
        });

    // jasperfx#1503: the contract itself (a delete only at the expected version or revision, a missing or deleted row is a
    // concurrency failure, revisions matched on equality, soft deletes, the tenant scope, rollback of the unit of work,
    // the refusal of a type without that version, and sharing a save with a revisioned write) is
    // GuidOptimisticConcurrencyCompliance's and NumericRevisionCompliance's now. What stays here: Marten's session
    // options, the overloads by identity type, pending changes and the identity map.

    [Fact]
    public async Task disabled_session_concurrency_still_honors_delete_expected_version()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));

        var doc = new VersionedDoc { Id = Guid.NewGuid(), Name = "original" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession(new SessionOptions
                     {
                         ConcurrencyChecks = ConcurrencyChecks.Disabled
                     }))
        {
            session.DeleteExpectedVersion<VersionedDoc>(doc.Id, Guid.NewGuid());
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }

        await using var query = store.QuerySession();
        (await query.LoadAsync<VersionedDoc>(doc.Id)).ShouldNotBeNull();
    }

    // The contract points confirmed for #6285 on top of the contributed facts above

    [Fact]
    public async Task object_and_string_id_overloads()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(StringVersionedDoc));

        var guidDoc = new VersionedDoc { Id = Guid.NewGuid(), Name = "guid" };
        var stringDoc = new StringVersionedDoc { Id = "s-" + Guid.NewGuid(), Name = "string" };
        await using (var session = store.LightweightSession())
        {
            session.Store(guidDoc);
            session.Store(stringDoc);
            await session.SaveChangesAsync();
        }

        Guid guidVersion, stringVersion;
        await using (var query = store.QuerySession())
        {
            guidVersion = (await query.MetadataForAsync(guidDoc))!.CurrentVersion;
            stringVersion = (await query.MetadataForAsync(stringDoc))!.CurrentVersion;
        }

        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedVersion<VersionedDoc>((object)guidDoc.Id, guidVersion);
            session.DeleteExpectedVersion<StringVersionedDoc>(stringDoc.Id, stringVersion);
            await session.SaveChangesAsync();
        }

        await using var after = store.QuerySession();
        (await after.LoadAsync<VersionedDoc>(guidDoc.Id)).ShouldBeNull();
        (await after.LoadAsync<StringVersionedDoc>(stringDoc.Id)).ShouldBeNull();
    }

    [Fact]
    public void pending_changes_report_the_version_checked_delete()
    {
        var store = VersionedStore();
        using var session = store.LightweightSession();

        var doc = new VersionedDoc { Id = Guid.NewGuid() };
        session.DeleteExpectedVersion(doc, Guid.NewGuid());

        var deletion = session.PendingChanges.DeletionsFor<VersionedDoc>().Single();
        deletion.Id.ShouldBe(doc.Id);
        deletion.Document.ShouldBeSameAs(doc);
    }

    [Fact]
    public async Task an_identity_map_session_forgets_the_deleted_document()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));

        var doc = new VersionedDoc { Id = Guid.NewGuid(), Name = "tracked" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        await using var tracked = store.IdentitySession();
        var loaded = await tracked.LoadAsync<VersionedDoc>(doc.Id);
        var version = (await tracked.MetadataForAsync(loaded!))!.CurrentVersion;

        tracked.DeleteExpectedVersion(loaded!, version);
        await tracked.SaveChangesAsync();

        (await tracked.LoadAsync<VersionedDoc>(doc.Id)).ShouldBeNull();
    }
}
