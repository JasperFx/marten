using System;
using System.Threading.Tasks;

using Bug1822;
using JasperFx;
using Marten.Schema;
using Marten.Testing.Harness;
using Weasel.Core;
using Weasel.Postgresql;

using Xunit;

namespace DocumentDbTests.Bugs
{
    public partial class index_regressions: OneOffConfigurationsContext
    {
        [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_1822_recreating_index_fails_if_there_are_more_than_one_change.should_be_able_to_migrate_schema_with_multiple_schema_changes")]
        public async Task should_be_able_to_migrate_schema_with_multiple_schema_changes()
        {
            using var documentStore = SeparateStore(x =>
            {
                x.AutoCreateSchemaObjects = AutoCreate.All;
                x.Schema.For<TestDocument>()
                    .Index(y => y.FirstName, index => index.Casing = ComputedIndex.Casings.Lower)
                    .Index(y => y.LastName, index => index.Casing = ComputedIndex.Casings.Lower);
            });

            await documentStore.Advanced.Clean.CompletelyRemoveAllAsync();
            await documentStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync(AutoCreate.All);

            using var secondDocumentStore = SeparateStore(x =>
            {
                x.AutoCreateSchemaObjects = AutoCreate.All;
                x.Schema.For<TestDocument>()
                    .Index(y => y.FirstName, index => index.Casing = ComputedIndex.Casings.Upper)
                    .Index(y => y.LastName, index => index.Casing = ComputedIndex.Casings.Upper);
            });

            await documentStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync(AutoCreate.All);
        }
    }
}

namespace Bug1822
{
    public class TestDocument
    {
        public Guid Id { get; set; }
        public string FirstName { get; set; }
        public string LastName { get; set; }
    }
}
