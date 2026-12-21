using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Linq.MatchesSql;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
namespace LinqTests.Bugs;

public class Bug_3087_using_JsonPath_with_MatchesSql: IntegrationContext
{
    public Bug_3087_using_JsonPath_with_MatchesSql(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Target)];


    [Fact]
    public async Task can_use_json_path_operations()
    {
        await theStore.BulkInsertDocumentsAsync(Target.GenerateRandomData(100).ToArray());

        var results = await theSession.Query<Target>().Where(x => !x.Children.Any()).ToListAsync();

        #region sample_using_matchesjsonpath

        var results2 = await theSession
            .Query<Target>().Where(x => x.MatchesSql('^', "d.data @? '$ ? (@.Children[*] == null || @.Children[*].size() == 0)'"))
            .ToListAsync();

        // older approach that only supports the ^ placeholder
        var results3 = await theSession
            .Query<Target>().Where(x => x.MatchesJsonPath("d.data @? '$ ? (@.Children[*] == null || @.Children[*].size() == 0)'"))
            .ToListAsync();

        #endregion
    }
}


