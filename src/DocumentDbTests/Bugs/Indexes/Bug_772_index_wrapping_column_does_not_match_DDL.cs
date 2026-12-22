using System.Threading.Tasks;
using Marten.Schema;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Weasel.Postgresql.Tables;
using Xunit;

namespace DocumentDbTests.Bugs;

public partial class index_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_772_index_wrapping_column_does_not_match_DDL.index_with_no_expression_should_match_DDL")] // Control
    public async Task index_with_no_expression_should_match_DDL()
    {
        StoreOptions(_ =>
        {
            _.Schema.For<Company>()
                .Duplicate(c => c.Name);
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_772_index_wrapping_column_does_not_match_DDL.index_with_expression_not_wrapping_column_should_match_DDL")] // Control
    public async Task index_with_expression_not_wrapping_column_should_match_DDL()
    {
        StoreOptions(_ =>
        {
            _.Schema.For<Company>()
                .Duplicate(c => c.Name, pgType: "jsonb", configure: id =>
                {
                    id.ToGinWithJsonbPathOps();
                });
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_772_index_wrapping_column_does_not_match_DDL.index_with_expression_wrapping_column_should_match_DDL_if_DDL_not_reformatted")] // Experiment, passed
    public async Task index_with_expression_wrapping_column_should_match_DDL_if_DDL_not_reformatted()
    {
        StoreOptions(_ =>
        {
            _.Schema.For<Company>()
                .Duplicate(c => c.Name, configure: id =>
                {
                    // The DDL for this expression is not reformatted,
                    // and so the index definition matches the DDL.
                    id.Mask = "lower(?)";
                    id.Name = id.Name + "_lower";
                });
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }


}