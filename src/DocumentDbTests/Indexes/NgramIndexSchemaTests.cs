using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Schema;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql.Tables;
using Xunit;

namespace DocumentDbTests.Indexes;

/// <summary>
/// The mt_grams_* functions are created in the schema of the store. A document with a schema of its own used to get an
/// ngram index that named mt_grams_vector in the schema of the document, and the migration failed with
/// 42883: function {document schema}.mt_grams_vector(text, boolean) does not exist.
/// </summary>
public class NgramIndexSchemaTests: OneOffConfigurationsContext
{
    public class Article
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = "";
    }

    private DocumentStore storeFor(string storeSchema, string documentSchema, bool useUnaccent = false)
    {
        return SeparateStore(opts =>
        {
            opts.DatabaseSchemaName = storeSchema;
            opts.Advanced.UseNGramSearchWithUnaccent = useUnaccent;
            opts.Schema.For<Article>().DatabaseSchemaName(documentSchema).NgramIndex(x => x.Title);
        });
    }

    // An ngram index left behind here holds on to the mt_grams_vector() in public, and then no other test can clean public
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await dropSchemaAsync("ngram_docs_c");
    }

    private static async Task dropSchemaAsync(string schemaName)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"drop schema if exists {schemaName} cascade", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task storeArticlesAsync(DocumentStore store)
    {
        await using var session = store.LightweightSession();
        session.Store(
            new Article { Title = "red hat and blue scarf" },
            new Article { Title = "blue shoes blue shoes blue shoes" },
            new Article { Title = "green garden tools" });
        await session.SaveChangesAsync();
    }

    // PostgreSQL prints a function in public without its schema and any other with it, so the comparison of the index
    // with the database has to be right for both.
    [Theory]
    [InlineData("ngram_store_a", "ngram_docs_a", false)]
    [InlineData("ngram_store_b", "ngram_docs_b", true)]
    [InlineData("public", "ngram_docs_c", false)]
    [InlineData("ngram_store_d", "public", false)]
    public async Task document_in_a_schema_of_its_own(string storeSchema, string documentSchema, bool useUnaccent)
    {
        foreach (var schemaName in new[] { storeSchema, documentSchema }.Where(x => x != "public"))
        {
            await dropSchemaAsync(schemaName);
        }

        var store = storeFor(storeSchema, documentSchema, useUnaccent);
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Article));
        await storeArticlesAsync(store);

        await using (var session = store.QuerySession())
        {
            var titles = await session.Query<Article>()
                .Where(x => x.Title.NgramSearch("blue sho"))
                .Select(x => x.Title)
                .ToListAsync();
            titles.ShouldBe(["blue shoes blue shoes blue shoes"]);

            var ranked = await session.Query<Article>()
                .Where(x => x.Title.NgramSearch("blue"))
                .OrderByNgramRank(x => x.Title, "blue shoes")
                .Select(x => x.Title)
                .ToListAsync();
            ranked.ShouldBe(["blue shoes blue shoes blue shoes", "red hat and blue scarf"]);
        }

        (await planForNgramSearchAsync(store)).ShouldContain("idx_ngram");

        // Neither a second store nor the same one finds anything left to change
        var second = storeFor(storeSchema, documentSchema, useUnaccent);
        await second.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        var before = await indexOidAsync(documentSchema);
        await second.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await indexOidAsync(documentSchema)).ShouldBe(before);
    }

    [Fact]
    public async Task storage_is_created_on_first_use()
    {
        await dropSchemaAsync("ngram_store_e");
        await dropSchemaAsync("ngram_docs_e");

        var store = storeFor("ngram_store_e", "ngram_docs_e");
        await storeArticlesAsync(store);

        await using var session = store.QuerySession();
        (await session.Query<Article>().CountAsync(x => x.Title.NgramSearch("garden"))).ShouldBe(1);
    }

    // The index depends on a function in another schema than its table
    [Fact]
    public async Task can_remove_all_the_storage()
    {
        await dropSchemaAsync("ngram_store_f");
        await dropSchemaAsync("ngram_docs_f");

        var store = storeFor("ngram_store_f", "ngram_docs_f");
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await store.Advanced.Clean.CompletelyRemoveAllAsync();
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public void ddl_of_a_document_in_the_schema_of_the_store()
    {
        ddlFor(storeFor("ngram_store_g", "ngram_store_g")).ShouldBe(
            "CREATE INDEX mt_doc_ngramindexschematests_article_idx_ngram_title ON ngram_store_g.mt_doc_ngramindexschematests_article USING gin (ngram_store_g.mt_grams_vector(data ->> 'Title',FALSE));");
    }

    [Fact]
    public void ddl_of_a_document_in_a_schema_of_its_own()
    {
        ddlFor(storeFor("ngram_store_g", "ngram_docs_g")).ShouldBe(
            "CREATE INDEX mt_doc_ngramindexschematests_article_idx_ngram_title ON ngram_docs_g.mt_doc_ngramindexschematests_article USING gin (ngram_store_g.mt_grams_vector(data ->> 'Title',FALSE));");
    }

    // The schema of the store may be set after the index
    [Fact]
    public void follows_a_store_schema_that_is_set_later()
    {
        var store = SeparateStore(opts =>
        {
            opts.Schema.For<Article>().DatabaseSchemaName("ngram_docs_g").NgramIndex(x => x.Title);
            opts.DatabaseSchemaName = "ngram_store_h";
        });

        ddlFor(store).ShouldContain("(ngram_store_h.mt_grams_vector(");
    }

    private static string ddlFor(DocumentStore store)
    {
        var table = store.Storage.Database.AllObjects().OfType<DocumentTable>().Single();
        return table.Indexes.OfType<NgramIndex>().Single().ToDDL(table);
    }

    private static async Task<uint> indexOidAsync(string documentSchema)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"select '{documentSchema}.mt_doc_ngramindexschematests_article_idx_ngram_title'::regclass::oid", conn);
        return (uint)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<string> planForNgramSearchAsync(DocumentStore store)
    {
        await using var session = store.QuerySession();
        var query = session.Query<Article>().Where(x => x.Title.NgramSearch("shoes")).ToCommand();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using (var setup = new NpgsqlCommand("set enable_seqscan = off", conn))
        {
            await setup.ExecuteNonQueryAsync();
        }

        await using var explain = new NpgsqlCommand("explain " + query.CommandText, conn);
        foreach (NpgsqlParameter p in query.Parameters)
        {
            explain.Parameters.Add(new NpgsqlParameter(p.ParameterName, p.NpgsqlDbType) { Value = p.Value });
        }

        var plan = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            plan.Add(reader.GetString(0));
        }

        return string.Join("\n", plan);
    }
}
