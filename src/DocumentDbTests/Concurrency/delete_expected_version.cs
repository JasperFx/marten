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

    [Fact]
    public void delete_expected_version_on_a_type_without_concurrency_throws()
    {
        var store = VersionedStore();
        using var session = store.LightweightSession();
        Should.Throw<InvalidOperationException>(() =>
            session.DeleteExpectedVersion(new PlainDoc { Id = Guid.NewGuid() }, Guid.NewGuid()));
    }

    [Fact]
    public void delete_expected_revision_on_a_guid_versioned_type_throws()
    {
        var store = VersionedStore();
        using var session = store.LightweightSession();
        Should.Throw<InvalidOperationException>(() =>
            session.DeleteExpectedRevision(new VersionedDoc { Id = Guid.NewGuid() }, 1));
    }

    [Fact]
    public async Task matching_version_deletes_the_document()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));

        var doc = new VersionedDoc { Id = Guid.NewGuid(), Name = "keep-until-delete" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        Guid version;
        await using (var query = store.QuerySession())
        {
            version = (await query.MetadataForAsync(doc))!.CurrentVersion;
        }

        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedVersion<VersionedDoc>(doc.Id, version);
            await session.SaveChangesAsync();
        }

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<VersionedDoc>(doc.Id)).ShouldBeNull();
        }
    }

    [Fact]
    public async Task stale_version_throws_and_leaves_the_document()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));

        var doc = new VersionedDoc { Id = Guid.NewGuid(), Name = "original" };
        Guid version;
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        await using (var query = store.QuerySession())
        {
            version = (await query.MetadataForAsync(doc))!.CurrentVersion;
        }

        await using (var session = store.LightweightSession())
        {
            var loaded = await session.LoadAsync<VersionedDoc>(doc.Id);
            loaded!.Name = "changed";
            session.Store(loaded);
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedVersion<VersionedDoc>(doc.Id, version);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<VersionedDoc>(doc.Id))!.Name.ShouldBe("changed");
        }
    }

    [Fact]
    public async Task ordinary_delete_still_succeeds_after_a_concurrent_update()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));

        var doc = new VersionedDoc { Id = Guid.NewGuid(), Name = "original" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        await using var session1 = store.LightweightSession();
        var loaded = await session1.LoadAsync<VersionedDoc>(doc.Id);

        await using (var session2 = store.LightweightSession())
        {
            var other = await session2.LoadAsync<VersionedDoc>(doc.Id);
            other!.Name = "from-other";
            session2.Store(other);
            await session2.SaveChangesAsync();
        }

        session1.Delete(loaded!);
        await session1.SaveChangesAsync();

        await using var query = store.QuerySession();
        (await query.LoadAsync<VersionedDoc>(doc.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task missing_document_throws_concurrency_exception()
    {
        var store = VersionedStore();
        await using var session = store.LightweightSession();
        session.DeleteExpectedVersion<VersionedDoc>(Guid.NewGuid(), Guid.NewGuid());
        await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
    }

    [Fact]
    public async Task entity_overload_deletes_when_the_version_matches()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));

        var doc = new VersionedDoc { Id = Guid.NewGuid(), Name = "by-entity" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession())
        {
            var loaded = await session.LoadAsync<VersionedDoc>(doc.Id);
            var version = (await session.MetadataForAsync(loaded!))!.CurrentVersion;
            session.DeleteExpectedVersion(loaded!, version);
            await session.SaveChangesAsync();
        }

        await using var query = store.QuerySession();
        (await query.LoadAsync<VersionedDoc>(doc.Id)).ShouldBeNull();
    }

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

    [Fact]
    public async Task matching_revision_deletes_the_document()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(RevisionedDoc));

        var doc = new RevisionedDoc { Id = Guid.NewGuid(), Name = "rev" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        doc.Version.ShouldBe(1);

        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedRevision<RevisionedDoc>(doc.Id, 1);
            await session.SaveChangesAsync();
        }

        await using var query = store.QuerySession();
        (await query.LoadAsync<RevisionedDoc>(doc.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task stale_revision_throws_and_leaves_the_document()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(RevisionedDoc));

        var doc = new RevisionedDoc { Id = Guid.NewGuid(), Name = "rev" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession())
        {
            var loaded = await session.LoadAsync<RevisionedDoc>(doc.Id);
            loaded!.Name = "next";
            session.UpdateRevision(loaded, 2);
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedRevision<RevisionedDoc>(doc.Id, 1);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }

        await using var query = store.QuerySession();
        (await query.LoadAsync<RevisionedDoc>(doc.Id))!.Name.ShouldBe("next");
    }

    [Fact]
    public async Task soft_delete_with_matching_version_marks_the_row_deleted_without_changing_version()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(SoftVersionedDoc));

        var doc = new SoftVersionedDoc { Id = Guid.NewGuid(), Name = "soft" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        Guid version;
        await using (var query = store.QuerySession())
        {
            version = (await query.MetadataForAsync(doc))!.CurrentVersion;
        }

        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedVersion<SoftVersionedDoc>(doc.Id, version);
            await session.SaveChangesAsync();
        }

        await using (var query = store.QuerySession())
        {
            // LoadAsync returns soft-deleted rows; LINQ queries hide them.
            (await query.Query<SoftVersionedDoc>().AnyAsync(x => x.Id == doc.Id)).ShouldBeFalse();
            var metadata = await query.MetadataForAsync(doc);
            metadata.ShouldNotBeNull();
            metadata.Deleted.ShouldBeTrue();
            metadata.CurrentVersion.ShouldBe(version);
        }

        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedVersion<SoftVersionedDoc>(doc.Id, version);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task mixed_batch_with_a_revisioned_upsert_keeps_result_sets_aligned()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(RevisionedDoc));

        var versioned = new VersionedDoc { Id = Guid.NewGuid(), Name = "gone" };
        var revisioned = new RevisionedDoc { Id = Guid.NewGuid(), Name = "one" };
        await using (var session = store.LightweightSession())
        {
            session.Store(versioned);
            session.Store(revisioned);
            await session.SaveChangesAsync();
        }

        Guid version;
        await using (var query = store.QuerySession())
        {
            version = (await query.MetadataForAsync(versioned))!.CurrentVersion;
        }

        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedVersion<VersionedDoc>(versioned.Id, version);
            revisioned.Name = "two";
            session.UpdateRevision(revisioned, 2);
            await session.SaveChangesAsync();
        }

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<VersionedDoc>(versioned.Id)).ShouldBeNull();
            (await query.LoadAsync<RevisionedDoc>(revisioned.Id))!.Name.ShouldBe("two");
            (await query.MetadataForAsync(revisioned))!.CurrentRevision.ShouldBe(2);
        }
    }

    // The contract points confirmed for #6285 on top of the contributed facts above

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public async Task a_revision_is_matched_on_equality(long expected)
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(RevisionedDoc));

        var doc = new RevisionedDoc { Id = Guid.NewGuid(), Name = "rev" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        // Stored at revision 1: neither a later nor an earlier expected revision matches
        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedRevision<RevisionedDoc>(doc.Id, expected);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }

        await using var query = store.QuerySession();
        (await query.LoadAsync<RevisionedDoc>(doc.Id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_soft_deleted_row_is_refused_by_the_revision_check_too()
    {
        var store = StoreOptions(opts => opts.Schema.For<RevisionedDoc>().UseNumericRevisions(true).SoftDeleted());

        var doc = new RevisionedDoc { Id = Guid.NewGuid(), Name = "rev" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedRevision<RevisionedDoc>(doc.Id, 1);
            await session.SaveChangesAsync();
        }

        await using (var query = store.QuerySession())
        {
            var metadata = await query.MetadataForAsync(doc);
            metadata!.Deleted.ShouldBeTrue();
            metadata.CurrentRevision.ShouldBe(1);
        }

        await using (var session = store.LightweightSession())
        {
            session.DeleteExpectedRevision<RevisionedDoc>(doc.Id, 1);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task a_failed_check_rolls_back_the_rest_of_the_unit_of_work()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));

        var doc = new VersionedDoc { Id = Guid.NewGuid(), Name = "original" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        var bystander = new VersionedDoc { Id = Guid.NewGuid(), Name = "bystander" };
        await using (var session = store.LightweightSession())
        {
            session.Store(bystander);
            session.DeleteExpectedVersion<VersionedDoc>(doc.Id, Guid.NewGuid());
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }

        await using var query = store.QuerySession();
        (await query.LoadAsync<VersionedDoc>(doc.Id)).ShouldNotBeNull();
        (await query.LoadAsync<VersionedDoc>(bystander.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task the_check_is_scoped_to_the_tenant_on_a_conjoined_table()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(TenantedVersionedDoc));

        var id = Guid.NewGuid();
        foreach (var tenant in new[] { "red", "blue" })
        {
            await using var session = store.LightweightSession(tenant);
            session.Store(new TenantedVersionedDoc { Id = id, Name = tenant });
            await session.SaveChangesAsync();
        }

        // Read through each tenant's own session: MetadataForAsync() looks the row up by id alone
        Guid redVersion, blueVersion;
        await using (var red = store.LightweightSession("red"))
        {
            redVersion = red.VersionFor((await red.LoadAsync<TenantedVersionedDoc>(id))!)!.Value;
        }

        await using (var blue = store.LightweightSession("blue"))
        {
            blueVersion = blue.VersionFor((await blue.LoadAsync<TenantedVersionedDoc>(id))!)!.Value;
        }

        redVersion.ShouldNotBe(blueVersion);

        // blue's version does not match red's row
        await using (var session = store.LightweightSession("red"))
        {
            session.DeleteExpectedVersion<TenantedVersionedDoc>(id, blueVersion);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }

        // red's own version deletes red's row only, here through a tenant scope of another tenant's session
        await using (var session = store.LightweightSession("blue"))
        {
            session.ForTenant("red").DeleteExpectedVersion<TenantedVersionedDoc>(id, redVersion);
            await session.SaveChangesAsync();
        }

        await using (var red = store.QuerySession("red"))
        {
            (await red.LoadAsync<TenantedVersionedDoc>(id)).ShouldBeNull();
        }

        await using var stillBlue = store.QuerySession("blue");
        (await stillBlue.LoadAsync<TenantedVersionedDoc>(id))!.Name.ShouldBe("blue");
    }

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
