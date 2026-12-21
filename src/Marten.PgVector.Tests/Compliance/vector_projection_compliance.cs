using JasperFx;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests.DotNet;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.PgVector.Projection;
using Marten.Testing.Harness;
using Npgsql;
using Xunit;
using Neutral = JasperFx.Events.Vectors;

namespace Marten.PgVector.Tests.Compliance;

/// <summary>A Marten vector projection whose map is declared by a delegate, for the shared suite's projections.</summary>
public class ComplianceVectorProjection(
    string tableName,
    Neutral.IEmbeddingProvider provider,
    Action<Neutral.VectorProjectionMap<string>> configure)
    : VectorProjection<string>(tableName, provider)
{
    protected override void Configure(Neutral.VectorProjectionMap<string> map) => configure(map);
}

/// <summary>Marten's side of the shared vector projection suite (jasperfx#1475).</summary>
public class MartenVectorProjectionFixture: VectorProjectionComplianceFixture
{
    private const string Schema = "pgvector_projection_compliance";

    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static readonly ComplianceEmbeddingProvider Provider = new();
    private static DocumentStore? _store;

    private IProjectionDaemon? _daemon;

    private static DocumentStore Store => _store ?? throw new InvalidOperationException("Not initialized");

    public override ComplianceEmbeddingProvider Embeddings => Provider;

    public override async ValueTask InitializeAsync()
    {
        if (_store != null) return;

        await Lock.WaitAsync(Cancellation);
        try
        {
            if (_store != null) return;

            var articles = new ComplianceVectorProjection(ComplianceVectorMaps.ArticlesName, Provider,
                ComplianceVectorMaps.Articles);
            var memos = new ComplianceVectorProjection(ComplianceVectorMaps.MemosName, Provider,
                ComplianceVectorMaps.Memos);

            var store = DocumentStore.For(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.DatabaseSchemaName = Schema;
                opts.Events.DatabaseSchemaName = Schema;
                opts.AutoCreateSchemaObjects = AutoCreate.All;
                opts.UsePgVector();
                opts.Events.StreamIdentity = StreamIdentity.AsString;

                // Marten runs an event-mapped vector projection inline; MapFromAggregate has to be async (#5451).
                opts.Projections.Add(articles, ProjectionLifecycle.Inline, ComplianceVectorMaps.ArticlesName);
                opts.Projections.Add(memos, ProjectionLifecycle.Async, ComplianceVectorMaps.MemosName);

                opts.Storage.ExtendedSchemaObjects.Add(articles.BuildTable(opts));
                opts.Storage.ExtendedSchemaObjects.Add(memos.BuildTable(opts));
            });

            await store.Advanced.Clean.CompletelyRemoveAllAsync(Cancellation);
            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            _store = store;
        }
        finally
        {
            Lock.Release();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        if (_daemon != null)
        {
            await _daemon.StopAllAsync();
            _daemon.Dispose();
        }
    }

    public override async Task ProjectAsync(string streamKey, params object[] events)
    {
        await using (var session = Store.LightweightSession())
        {
            session.Events.Append(streamKey, events);
            await session.SaveChangesAsync(Cancellation);
        }

        if (_daemon == null)
        {
            _daemon = await Store.BuildProjectionDaemonAsync();
            await _daemon.StartAllAsync();
        }

        await _daemon.WaitForNonStaleData(TimeSpan.FromSeconds(30));
    }

    public override Task<ComplianceStoredEmbedding?> LoadArticleAsync(string id)
        => loadAsync(ComplianceVectorMaps.ArticlesName, id);

    public override Task<ComplianceStoredEmbedding?> LoadMemoAsync(string id)
        => loadAsync(ComplianceVectorMaps.MemosName, id);

    public override async Task SeedArticleAsync(string id, string content, string contentHash)
    {
        await using var session = Store.LightweightSession();
        session.QueueSqlCommand(
            $"insert into {Schema}.{ComplianceVectorMaps.ArticlesName} "
            + "(id, embedding, content_text, content_hash, last_updated) "
            + "values (?, '[0,0,0]'::vector(3), ?, ?, now())",
            id, content, contentHash);
        await session.SaveChangesAsync(Cancellation);
    }

    public override object BuildProjection(Action<Neutral.VectorProjectionMap<string>> configure)
        => new ComplianceVectorProjection("compliance_ad_hoc_vectors", Provider, configure);

    public override async Task ApplyDirectlyAsync(Action<Neutral.VectorProjectionMap<string>> configure,
        IReadOnlyList<IEvent> events)
    {
        var projection = new ComplianceVectorProjection(ComplianceVectorMaps.ArticlesName, Provider, configure);

        await using var session = Store.LightweightSession();
        await projection.ApplyAsync(session, events, Cancellation);
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task<ComplianceStoredEmbedding?> loadAsync(string table, string id)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Cancellation);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select content_text, content_hash from {Schema}.{table} where id = $1";
        cmd.Parameters.Add(new NpgsqlParameter { Value = id });

        await using var reader = await cmd.ExecuteReaderAsync(Cancellation);
        if (!await reader.ReadAsync(Cancellation)) return null;

        return new ComplianceStoredEmbedding(id,
            await reader.IsDBNullAsync(0, Cancellation) ? null : reader.GetString(0),
            await reader.IsDBNullAsync(1, Cancellation) ? null : reader.GetString(1));
    }
}

[Collection("Marten.PgVector")]
public class vector_projection_compliance: VectorProjectionCompliance<MartenVectorProjectionFixture>;
