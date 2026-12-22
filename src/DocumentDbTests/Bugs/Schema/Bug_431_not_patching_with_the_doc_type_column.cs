using System.Threading.Tasks;
using JasperFx;
using Marten.Testing;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace DocumentDbTests.Bugs;

public partial class schema_migration_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_431_not_patching_with_the_doc_type_column.should_add_a_missing_doc_type_column_in_patch")]
    public async Task should_add_a_missing_doc_type_column_in_patch()
    {
        StoreOptions(_ =>
        {
            _.AutoCreateSchemaObjects = AutoCreate.All;
            _.Connection(ConnectionSource.ConnectionString);
            _.Schema.For<User>();
        });


        await theStore.EnsureStorageExistsAsync(typeof(User));


        var store2 = SeparateStore(_ =>
        {
            _.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            _.Schema.For<User>().AddSubClass<SuperUser>();
        });

        await store2.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await store2.Storage.Database.AssertDatabaseMatchesConfigurationAsync();



    }
}
