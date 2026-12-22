using System;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Services;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Concurrency;

/// <summary>
/// #6093: AssertExpectedVersion / AssertExpectedRevision check a document at commit
/// without writing it, and throw ConcurrencyException on mismatch.
/// </summary>
public class assert_expected_version: OneOffConfigurationsContext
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
    public void assert_expected_version_on_a_type_without_concurrency_throws()
    {
        var store = VersionedStore();
        using var session = store.LightweightSession();
        Should.Throw<InvalidOperationException>(() =>
            session.AssertExpectedVersion(new PlainDoc { Id = Guid.NewGuid() }, Guid.NewGuid()));
    }

    [Fact]
    public async Task matching_version_succeeds_without_changing_the_document()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));

        var doc = new VersionedDoc { Id = Guid.NewGuid(), Name = "stable" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        Guid version;
        DateTimeOffset lastModified;
        await using (var query = store.QuerySession())
        {
            var metadata = (await query.MetadataForAsync(doc))!;
            version = metadata.CurrentVersion;
            lastModified = metadata.LastModified;
        }

        await using (var session = store.LightweightSession())
        {
            session.AssertExpectedVersion<VersionedDoc>(doc.Id, version);
            await session.SaveChangesAsync();
        }

        await using (var query = store.QuerySession())
        {
            var loaded = await query.LoadAsync<VersionedDoc>(doc.Id);
            loaded.ShouldNotBeNull();
            loaded.Name.ShouldBe("stable");
            var metadata = (await query.MetadataForAsync(doc))!;
            metadata.CurrentVersion.ShouldBe(version);
            metadata.LastModified.ShouldBe(lastModified);
        }
    }

    [Fact]
    public async Task stale_version_throws_and_rolls_back_other_writes()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));

        var guarded = new VersionedDoc { Id = Guid.NewGuid(), Name = "guarded" };
        var other = new VersionedDoc { Id = Guid.NewGuid(), Name = "other" };
        await using (var session = store.LightweightSession())
        {
            session.Store(guarded);
            session.Store(other);
            await session.SaveChangesAsync();
        }

        Guid version;
        await using (var query = store.QuerySession())
        {
            version = (await query.MetadataForAsync(guarded))!.CurrentVersion;
        }

        await using (var session = store.LightweightSession())
        {
            var loaded = await session.LoadAsync<VersionedDoc>(guarded.Id);
            loaded!.Name = "changed";
            session.Store(loaded);
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession())
        {
            var otherLoaded = await session.LoadAsync<VersionedDoc>(other.Id);
            session.AssertExpectedVersion<VersionedDoc>(guarded.Id, version);
            otherLoaded!.Name = "should-not-stick";
            session.Store(otherLoaded);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<VersionedDoc>(guarded.Id))!.Name.ShouldBe("changed");
            (await query.LoadAsync<VersionedDoc>(other.Id))!.Name.ShouldBe("other");
        }
    }

    [Fact]
    public async Task missing_document_throws_concurrency_exception()
    {
        var store = VersionedStore();
        await using var session = store.LightweightSession();
        session.AssertExpectedVersion<VersionedDoc>(Guid.NewGuid(), Guid.NewGuid());
        await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
    }

    [Fact]
    public async Task entity_overload_checks_the_loaded_version()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));

        var doc = new VersionedDoc { Id = Guid.NewGuid(), Name = "entity" };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession())
        {
            var loaded = await session.LoadAsync<VersionedDoc>(doc.Id);
            var version = (await session.MetadataForAsync(loaded!))!.CurrentVersion;
            session.AssertExpectedVersion(loaded!, version);
            await session.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task disabled_session_concurrency_still_honors_the_assertion()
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
            session.AssertExpectedVersion<VersionedDoc>(doc.Id, Guid.NewGuid());
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task matching_revision_succeeds_without_changing_the_revision()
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
            session.AssertExpectedRevision<RevisionedDoc>(doc.Id, 1);
            await session.SaveChangesAsync();
        }

        await using var query = store.QuerySession();
        (await query.LoadAsync<RevisionedDoc>(doc.Id))!.Version.ShouldBe(1);
        (await query.MetadataForAsync(doc))!.CurrentRevision.ShouldBe(1);
    }

    [Fact]
    public async Task stale_revision_throws()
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
            session.AssertExpectedRevision<RevisionedDoc>(doc.Id, 1);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }

        await using var query = store.QuerySession();
        (await query.LoadAsync<RevisionedDoc>(doc.Id))!.Name.ShouldBe("next");
    }

    [Fact]
    public async Task soft_deleted_document_fails_the_assertion()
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
            session.Delete(doc);
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession())
        {
            session.AssertExpectedVersion<SoftVersionedDoc>(doc.Id, version);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task mixed_batch_with_a_revisioned_upsert_keeps_result_sets_aligned()
    {
        var store = VersionedStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(VersionedDoc));
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(RevisionedDoc));

        var versioned = new VersionedDoc { Id = Guid.NewGuid(), Name = "guarded" };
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
            session.AssertExpectedVersion<VersionedDoc>(versioned.Id, version);
            revisioned.Name = "two";
            session.UpdateRevision(revisioned, 2);
            await session.SaveChangesAsync();
        }

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<VersionedDoc>(versioned.Id))!.Name.ShouldBe("guarded");
            (await query.MetadataForAsync(versioned))!.CurrentVersion.ShouldBe(version);
            (await query.LoadAsync<RevisionedDoc>(revisioned.Id))!.Name.ShouldBe("two");
            (await query.MetadataForAsync(revisioned))!.CurrentRevision.ShouldBe(2);
        }
    }
}
