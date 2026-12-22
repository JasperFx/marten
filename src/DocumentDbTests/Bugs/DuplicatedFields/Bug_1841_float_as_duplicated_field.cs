using System;
using System.Threading.Tasks;
using Marten.Schema;
using Marten.Testing.Harness;
using Xunit;

namespace DocumentDbTests.Bugs;

public partial class duplicated_field_shared_store_regressions: IntegrationContext
{
    public duplicated_field_shared_store_regressions(DefaultStoreFixture fixture): base(fixture)
    {
    }


    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_1841_float_as_duplicated_field.let_it_work")]
    public async Task let_it_work()
    {
        var doc = new FloatValueDoc {Value = 123.45f};
        theSession.Store(doc);

        await theSession.SaveChangesAsync();


    }
}

public class FloatValueDoc
{
    public Guid Id { get; set; }

    [DuplicateField]
    public float Value { get; set; }

}