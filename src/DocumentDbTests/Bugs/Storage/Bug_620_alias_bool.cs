using System;
using System.Threading.Tasks;
using Marten.Schema;
using Marten.Testing;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Xunit;

namespace DocumentDbTests.Bugs;

public partial class document_storage_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_620_alias_bool.can_canonicize_bool")]
    public async Task can_canonicize_bool()
    {
        using (var store1 = SeparateStore())
        {
            await store1.EnsureStorageExistsAsync(typeof(DocWithBool));

            await store1.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        }

        using (var store2 = SeparateStore(_ =>
               {
                   _.Schema.For<DocWithBool>();
               }))
        {
            await store2.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        }
    }
}

public class DocWithBool
{
    public Guid Id;

    [DuplicateField(PgType = "bool")]
    public bool IsTrue { get; set; }
}