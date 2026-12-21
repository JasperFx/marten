using System;
using System.Threading.Tasks;
using Marten.Testing.Harness;
using Xunit;

namespace DocumentDbTests.Bugs;

public partial class foreign_key_regressions: OneOffConfigurationsContext
{
    public class Category
    {
        public Guid Id { get; set; }
        public Guid? ParentId { get; set; }
        public string Name { get; set; }
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_628_fk_from_doc_to_itself.can_reference_itself_as_an_fk")]
    public async Task can_reference_itself_as_an_fk()
    {
        StoreOptions(_ =>
        {
            _.Schema.For<Category>().ForeignKey<Category>(x => x.ParentId);
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

}