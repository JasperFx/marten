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
    public async Task equality_on_a_child_object_compares_its_stored_json()
    {
        // #6332: == on a member Marten stores as a child object used to throw a BadLinqExpressionException.
        // It now compares the stored JSON with the value as the store serializes it
        var doc = new MyClass { Id = System.Guid.NewGuid().ToString(), CustomObject = new CustomObject { Name = "Bug1473" } };
        var other = new MyClass { Id = System.Guid.NewGuid().ToString(), CustomObject = new CustomObject { Name = "Other" } };
        theSession.Store(doc, other);
        await theSession.SaveChangesAsync();

        var found = await theSession
            .Query<MyClass>()
            .Where(x => x.CustomObject == new CustomObject { Name = "Bug1473" })
            .ToListAsync();

        found.Select(x => x.Id).ShouldBe([doc.Id]);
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
