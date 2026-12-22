using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Shouldly;
using Marten;

namespace LinqTests.Bugs;

public partial class linq_error_regressions: IntegrationContext
{
    public linq_error_regressions(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // The union of the folded classes' lists (#6365)
    protected override IEnumerable<Type> ClearedBeforeEachTest =>
    [
        typeof(TestClass),
        typeof(DictionaryTarget),
        typeof(Parent),
    ];


    // This class used to own a schema of its own; on the shared store it starts from empty tables

    public class TestClass
    {
        public int Id { get; set; }
    }

    internal TestClass TestNullObject { get; set; }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_118_bad_exception_message_Tests.When_Property_Is_Null_Exception_Should_Be_Null_Reference_Exception")]
    public async Task When_Property_Is_Null_Exception_Should_Be_Null_Reference_Exception()
    {
        await Should.ThrowAsync<BadLinqExpressionException>(async () =>
        {
            await theSession.Query<TestClass>().Where(x => x.Id == TestNullObject.Id).ToListAsync();
        });
    }

}
