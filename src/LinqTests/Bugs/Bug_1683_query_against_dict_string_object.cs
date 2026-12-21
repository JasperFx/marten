using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
namespace LinqTests.Bugs;

public class Bug_1683_query_against_dict_string_object: IntegrationContext
{
    public Bug_1683_query_against_dict_string_object(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(MyData)];


    public class MyData
    {
        public Dictionary<string, object> Data { get; set; } = new();
        public Guid Id { get; set; }
    }

    [Fact]
    public async Task try_to_query_through_dictionary_and_do_not_blow_up()
    {
        var data1 = new MyData {Data = new Dictionary<string, object> {{"hello", 1}}};
        var data2 = new MyData {Data = new Dictionary<string, object> {{"hello", 7}}};

        theSession.Store(data1, data2);
        await theSession.SaveChangesAsync();

        var q1 = await theSession.Query<MyData>().Where(p => p.Data["hello"] == (object)7)
            .FirstOrDefaultAsync();

        q1.Id.ShouldBe(data2.Id);


    }
}
