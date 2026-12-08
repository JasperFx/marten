using System;
using System.Threading.Tasks;
using JasperFx;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;
using Neutral = JasperFx.Events.Vectors;

namespace Marten.PgVector.Tests.SingleTenancy;

/// <summary>
///     A <c>VectorIndex</c> reads as unchanged once it has been created.
/// </summary>
/// <remarks>
///     It did not: the index was declared as <c>((data ->> 'x')::vector(n))</c>, Weasel reads an existing
///     index's casts back as <c>CAST(… as vector(n))</c>, and the two never compared equal. Every
///     <c>ApplyAllConfiguredChangesToDatabaseAsync</c> dropped and rebuilt the HNSW index (a full build,
///     holding a lock that blocks writes to the table), and <c>AssertDatabaseMatchesConfigurationAsync</c>
///     (<c>db-assert</c>) failed on every database that had one. Nothing caught it because the other tests
///     read the catalog and the plan, both of which were right.
/// </remarks>
[Collection("Marten.PgVector")]
public class vector_index_migrations
{
    [Theory]
    [InlineData(Neutral.DistanceFunction.Cosine, false, Casing.Default)]
    [InlineData(Neutral.DistanceFunction.L2, false, Casing.Default)]
    [InlineData(Neutral.DistanceFunction.InnerProduct, false, Casing.Default)]
    [InlineData(Neutral.DistanceFunction.Cosine, true, Casing.Default)]
    [InlineData(Neutral.DistanceFunction.Cosine, false, Casing.CamelCase)]
    public async Task a_migrated_database_matches_the_configuration_and_the_next_migration_keeps_the_index(
        Neutral.DistanceFunction distance, bool hnswParameters, Casing casing)
    {
        var schema = $"pgvector_index_migrations_{distance}_{hnswParameters}_{casing}".ToLowerInvariant();

        using var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = schema;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.UseSystemTextJsonForSerialization(casing: casing);
            opts.UsePgVector();
            opts.RegisterDocumentType<IndexedDoc>();

            if (hnswParameters)
            {
                opts.VectorIndex<IndexedDoc>(x => x.Embedding, dimensions: 3, distance, m: 16, efConstruction: 64);
            }
            else
            {
                opts.VectorIndex<IndexedDoc>(x => x.Embedding, dimensions: 3, distance);
            }
        });

        await store.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        var created = await IndexOidAsync(schema, distance);

        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync(TestContext.Current.CancellationToken);

        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await IndexOidAsync(schema, distance)).ShouldBe(created, "the second migration dropped and created the index again");
    }

    private static async Task<uint> IndexOidAsync(string schema, Neutral.DistanceFunction distance)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select '{schema}.idx_mt_doc_indexeddoc_embedding_{distance.ToString().ToLowerInvariant()}'::regclass::oid";
        return (uint)(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }
}
