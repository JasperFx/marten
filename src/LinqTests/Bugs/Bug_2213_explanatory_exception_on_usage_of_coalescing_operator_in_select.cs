using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public class Bug_2213_explanatory_exception_on_usage_of_coalescing_operator_in_select: IntegrationContext
{
    public Bug_2213_explanatory_exception_on_usage_of_coalescing_operator_in_select(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Parent)];

    [Fact]
    public async Task throw_nice_message()
    {
        var ex = await Should.ThrowAsync<BadLinqExpressionException>(async () =>
        {
            var targets = await theSession.Query<Parent>()
                .OrderBy(x => (x.First ?? x.Second).Name).ToListAsync();
        });

        // #5957: a computed key is translated or refused with the reason; a coalesce has no translation
        ex.Message.ShouldStartWith("Marten cannot translate the OrderBy() key '(x.First ?? x.Second).Name'");


    }
}

public class Parent
{
    public Guid Id { get; set; }
    public Child First { get; set; }
    public Child Second { get; set; }
}

public class Child
{
    public string Name { get; set; }
}
