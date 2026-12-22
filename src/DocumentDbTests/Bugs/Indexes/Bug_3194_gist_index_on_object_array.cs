using System;
using System.Threading.Tasks;
using Marten.Testing.Harness;
using Xunit;

namespace DocumentDbTests.Bugs;

public partial class index_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_3194_gist_index_on_object_array.can_create_the_index")]
    public async Task can_create_the_index()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<DocWithObjectArray>().Index(x => x.Items, y => y.ToGinWithJsonbPathOps());
        });

        theSession.Store(new DocWithObjectArray{Items = []});
        await theSession.SaveChangesAsync();
    }
}

public class DocWithObjectArray
{
    public Guid Id { get; set; }
    public object[] Items { get; set; }
}
