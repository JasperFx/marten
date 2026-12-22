using System;
using System.Threading.Tasks;
using Marten.Services;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

// This was to address GH-86
public partial class document_storage_shared_store_regressions: IntegrationContext
{

    [Fact(DisplayName = "DocumentDbTests.Bugs.ability_to_persist_nested_types_Tests.can_persist_and_load_nested_types")]
    public async Task can_persist_and_load_nested_types()
    {
        var doc1 = new MyDocument();

        theSession.Store(doc1);
        await theSession.SaveChangesAsync();

        var doc2 = await theSession.LoadAsync<MyDocument>(doc1.Id);
        doc2.ShouldNotBeNull();
    }

    public class MyDocument
    {
        public Guid Id = Guid.NewGuid();
    }

}
