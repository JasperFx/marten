using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten.Pagination;
using Marten.Testing.Harness;
using Shouldly;
namespace LinqTests.Bugs;

public class Bug_2553_Include_with_ToPagedList: IntegrationContext
{
    public Bug_2553_Include_with_ToPagedList(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Bar)];

    public record Foo(Guid Id);

    public record Bar(Guid Id, Guid FooId);

    [Fact]
    public async Task query_should_return_included_docs()
    {
        var foos = Enumerable.Range(start: 0, count: 100).Select(i => new Foo(Guid.NewGuid())).ToArray();
        var bars = Enumerable.Range(start: 0, count: 100).Select(i => new Bar(Guid.NewGuid(), FooId: foos[i].Id));

        foreach (var foo in foos)
        {
            theSession.Store(foo);
        }

        foreach (var bar in bars)
        {
            theSession.Store(bar);
        }

        await theSession.SaveChangesAsync();

        var includedFoos = new Dictionary<Guid, Foo>();

        var queriedBars = await theSession.Query<Bar>()
            .Include(bar => bar.FooId, dictionary: includedFoos)
            .ToPagedListAsync(pageNumber: 1, pageSize: 4);

        foreach (var queriedBar in queriedBars)
        {
            includedFoos.ShouldContainKey(key: queriedBar.FooId);
        }
    }
}
