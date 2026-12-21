using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Schema;
using Marten.Testing.Harness;
using Shouldly;
namespace LinqTests.Bugs;

public class child_parent_inclusion_bug: IntegrationContext
{
    public child_parent_inclusion_bug(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Child)];


    [Fact]
    public async Task WhereStatementIsRespectedWhenIncludingParent()
    {
        theStore.Options.Storage.MappingFor(typeof(Child))
            .IdMember.Name.ShouldBe("Id");

        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();

        theSession.Insert(new Parent(parentId));
        theSession.Insert(new Parent(Guid.NewGuid()));

        theSession.Insert(new Child
        {
            Id = childId,
            ParentId = parentId
        });

        theSession.Insert(new Child
        {
            Id = Guid.NewGuid(),
            ParentId = parentId
        });

        await theSession.SaveChangesAsync();

        var parents = new Dictionary<Guid, Parent>();

        var items = await theSession.Query<Child>()
            .Include(q => q.ParentId, parents)  // Removing this line gets the test to pass!
            .Where(x => x.Id == childId)
            .ToListAsync();

        Assert.Single(items);
    }

    public record Parent(Guid Id);

    public record Child
    {
        public Guid Id { get; init; }

        [ForeignKey(typeof(Parent))]
        public Guid ParentId { get; init; }
    };
}
