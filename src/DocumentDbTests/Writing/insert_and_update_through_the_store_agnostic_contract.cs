using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events.Documents;
using Marten.Exceptions;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Writing;

/// <summary>
/// #6359. JasperFx's store-agnostic <see cref="IDocumentWriteOperations" /> declares single-document
/// <c>Insert&lt;T&gt;(T)</c> and <c>Update&lt;T&gt;(T)</c> as default members that throw
/// <see cref="System.NotSupportedException" />. A call through that interface (and F#'s <c>session.Insert(doc)</c>,
/// which binds the single-document member) has to reach Marten's own insert and update.
/// </summary>
public class insert_and_update_through_the_store_agnostic_contract: IntegrationContext
{
    public insert_and_update_through_the_store_agnostic_contract(DefaultStoreFixture fixture): base(fixture)
    {
    }

    [Fact]
    public async Task insert_one_document()
    {
        var target = Target.Random();

        await using (var session = theStore.LightweightSession())
        {
            IDocumentWriteOperations operations = session;
            operations.Insert(target);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task insert_refuses_an_existing_document()
    {
        var target = Target.Random();
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        await using var session = theStore.LightweightSession();
        IDocumentWriteOperations operations = session;
        operations.Insert(target);

        await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync());
    }

    [Fact]
    public async Task update_one_document()
    {
        var target = Target.Random();
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        target.Number = 54321;
        await using (var session = theStore.LightweightSession())
        {
            IDocumentWriteOperations operations = session;
            operations.Update(target);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id))!.Number.ShouldBe(54321);
    }

    [Fact]
    public async Task update_refuses_a_missing_document()
    {
        await using var session = theStore.LightweightSession();
        IDocumentWriteOperations operations = session;
        operations.Update(Target.Random());

        await Should.ThrowAsync<NonExistentDocumentException>(() => session.SaveChangesAsync());
    }

    [Fact]
    public async Task insert_and_update_through_an_identity_map_session()
    {
        var target = Target.Random();

        await using (var session = theStore.IdentitySession())
        {
            IDocumentWriteOperations operations = session;
            operations.Insert(target);
            await session.SaveChangesAsync();
        }

        target.Number = 777;
        await using (var session = theStore.IdentitySession())
        {
            IDocumentWriteOperations operations = session;
            operations.Update(target);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id))!.Number.ShouldBe(777);
    }
}
