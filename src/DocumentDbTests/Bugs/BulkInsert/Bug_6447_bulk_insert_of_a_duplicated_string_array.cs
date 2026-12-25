using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Npgsql;
using Weasel.Postgresql;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace DocumentDbTests.Bugs;

/// <summary>
/// #6447. A duplicated string[] member is a varchar[] column, but the binary COPY wrote it as text[], which COPY
/// refuses (42804: "binary data has array element type 25 (text) instead of expected 1043"). Store was fine,
/// because a parameter is cast by the server.
/// </summary>
public partial class bulk_insert_regressions
{
    [Theory(DisplayName = "DocumentDbTests.Bugs.Bug_6447_bulk_insert_of_a_duplicated_string_array.bulk_insert_a_duplicated_string_array")]
    [InlineData(BulkInsertMode.InsertsOnly)]
    [InlineData(BulkInsertMode.IgnoreDuplicates)]
    [InlineData(BulkInsertMode.OverwriteExisting)]
    [InlineData(BulkInsertMode.OverwriteIfVersionMatches)]
    public async Task bulk_insert_a_duplicated_string_array(BulkInsertMode mode)
    {
        StoreOptions(opts => opts.Schema.For<Target>().Duplicate(x => x.TagsArray));
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Target));

        var docs = Target.GenerateRandomData(3).ToArray();
        docs[0].TagsArray = ["red", "green"];
        docs[1].TagsArray = [];
        docs[2].TagsArray = null;

        await theStore.BulkInsertAsync(docs, mode);

        await using var query = theStore.QuerySession();
        (await query.Query<Target>().CountAsync()).ShouldBe(3);

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand($"select tags_array from {SchemaName}.mt_doc_target where id = :id");
        cmd.Parameters.AddWithValue("id", docs[0].Id);
        ((string[])(await cmd.ExecuteScalarAsync())!).ShouldBe(["red", "green"]);
    }
}
