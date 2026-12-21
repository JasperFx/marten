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

    private DocumentStore VersionedStore()
        => StoreOptions(opts =>
        {
            opts.Schema.For<VersionedDoc>().UseOptimisticConcurrency(true);
            opts.Schema.For<SoftVersionedDoc>().UseOptimisticConcurrency(true).SoftDeleted();
            opts.Schema.For<RevisionedDoc>().UseNumericRevisions(true);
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
}
