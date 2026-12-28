using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.HierarchicalStorage;

// marten#6412: persist_and_load_subclass (and its async twin), persist_and_load_top_level, persist_and_delete_subclass and
// persist_and_delete_subclass_2 are DocumentHierarchyCompliance facts since JasperFx 3.41.0:
// an_identity_session_hands_back_the_stored_instance_through_the_root_and_the_subclass and
// an_identity_session_forgets_a_deleted_subclass(byDocument: true/false). The two below stay: they load a deleted root-type
// document in the identity session that deleted it, and the shared persist_and_delete_top_level uses a lightweight session.
public class persist_and_load_for_hierarchy_Tests: end_to_end_document_hierarchy_usage_Tests
{
    [Fact]
    public async Task persist_and_delete_top()
    {
        using var session = theStore.IdentitySession();
        session.Store(user1);
        await session.SaveChangesAsync();

        session.Delete<User>(user1.Id);
        await session.SaveChangesAsync();

        (await session.LoadAsync<User>(user1.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task persist_and_delete_top_2()
    {
        using var session = theStore.IdentitySession();
        session.Store(user1);
        await session.SaveChangesAsync();

        session.Delete(user1);
        await session.SaveChangesAsync();

        (await session.LoadAsync<User>(user1.Id)).ShouldBeNull();
    }
}
