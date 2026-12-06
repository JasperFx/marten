using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public class Bug_1473_warn_about_custom_value_types_in_linq : IntegrationContext
{
    public Bug_1473_warn_about_custom_value_types_in_linq(DefaultStoreFixture fixture) : base(fixture)
    {
    }

    [Fact]
    public async Task get_a_descriptive_exception_message()
    {
        var ex = await Should.ThrowAsync<BadLinqExpressionException>(async () =>
        {
            await theSession
                .Query<MyClass>()
                .Where(x => x.CustomObject == new CustomObject())
                .ToListAsync();
        });

        // #6223: the message ends with a link to the error reference page
        ex.Message.ShouldBe(JasperFx.ExceptionHelpLink.AppendTo(
            "Marten cannot support custom value types in Linq expression. Please query on either simple properties of the value type, or register a custom IMemberSource for this value type.",
            Marten.Exceptions.MartenErrorReference.BadLinqExpression));
    }
}

public class MyClass
{
    public string Id { get; set; }
    public CustomObject CustomObject { get; set; }
}

public class CustomObject
{
    public string Name { get; set; }
}
