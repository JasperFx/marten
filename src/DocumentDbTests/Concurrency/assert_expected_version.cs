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

    // jasperfx#1503: the assertions themselves (writing nothing at the expected version, a stale or missing document or a
    // soft-deleted one refused with the rest of the unit of work rolled back, the entity overload, revisions, the refusal
    // of a type without that version, and sharing a save with a revisioned write) are GuidOptimisticConcurrencyCompliance's
    // and NumericRevisionCompliance's now. What stays here: Marten's session options.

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
}
