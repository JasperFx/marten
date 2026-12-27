using System;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Metadata;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Concurrency;

public class RevisionedNote: IRevisioned
{
    public Guid Id { get; set; }
    public int Version { get; set; }
}

public class optimistic_concurrency_policy_samples: OneOffConfigurationsContext
{
    [Fact]
    public async Task version_for()
    {
        StoreOptions(opts =>
        {
            #region sample_all_documents_enforce_optimistic_concurrency

            opts.Policies.AllDocumentsEnforceOptimisticConcurrency();

            #endregion
        });

        var user = new User { UserName = "one" };
        theSession.Store(user);
        await theSession.SaveChangesAsync();

        await using var session = theStore.LightweightSession();

        #region sample_version_for

        var loaded = await session.LoadAsync<User>(user.Id);

        // The version this session loaded, with no trip to the database
        Guid? version = session.VersionFor(loaded);

        #endregion

        version.ShouldBe((await session.MetadataForAsync(loaded)).CurrentVersion);

        // Not known to this session
        session.VersionFor(new User()).ShouldBeNull();

        // A query session doesn't track versions
        await using var query = theStore.QuerySession();
        var queried = await query.LoadAsync<User>(user.Id);
        query.VersionFor(queried).ShouldBeNull();
    }

    [Fact]
    public async Task policy_with_a_revisioned_type()
    {
        StoreOptions(opts => opts.Policies.AllDocumentsEnforceOptimisticConcurrency());

        await Should.ThrowAsync<InvalidDocumentException>(async () =>
        {
            theSession.Store(new RevisionedNote());
            await theSession.SaveChangesAsync();
        });
    }
}
