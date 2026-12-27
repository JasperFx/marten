using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events.Aggregation;
using Marten.Exceptions;
using Marten.Services;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;
using Neutral = JasperFx.Events.Vectors;

namespace Marten.PgVector.Tests.SingleTenancy;

/// <summary>
///     marten#6420: the searches write their own SQL, and read the version of a projection that the session reads
/// </summary>
[Collection("Marten.PgVector")]
public class vector_search_with_two_projection_versions
{
    private static DocumentStore storeFor(SearchableNoteProjection projection,
        Action<StoreOptions>? configure = null) => DocumentStore.For(opts =>
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = "pgvector_two_versions";
        opts.AutoCreateSchemaObjects = AutoCreate.All;
        opts.UsePgVector();
        opts.Projections.Add(projection, ProjectionLifecycle.Async);
        configure?.Invoke(opts);
    });

    [Fact]
    public async Task a_new_vector_index_is_only_for_the_new_version()
    {
        var token = TestContext.Current.CancellationToken;
        await using (var release1 = storeFor(new SearchableNoteProjection("release 1", 1)))
        {
            await release1.Advanced.Clean.CompletelyRemoveAllAsync(token);
            await release1.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            await using var writing = release1.LightweightSession();
            writing.Events.StartStream(Guid.NewGuid(), new SearchableNoteWritten("a note about boats"));
            await writing.SaveChangesAsync(token);
            await catchUp(release1);
        }

        await using var store = storeFor(new SearchableNoteProjection("release 2", 2, 1), opts =>
        {
            opts.VectorIndex<SearchableNote>(x => x.Embedding, 3, Neutral.DistanceFunction.L2);

            // Not in the table of version 1, so the mapping is built again without it
            opts.Schema.For<SearchableNote>().Duplicate(x => x.Text);
        });
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync(token);

        await catchUp(store);
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync(token);

        await using var session = store.QuerySession();
        (await session.QueryAsync<string>(
                "select indexname from pg_indexes where schemaname = 'pgvector_two_versions' and indexname like '%embedding%'",
                token))
            .ShouldHaveSingleItem().ShouldBe("idx_mt_doc_searchablenote_2_embedding_l2");

        // The search still knows the index, and refuses a vector of another length than the one it was declared with
        ReadOnlyMemory<float> tooShort = new[] { 1f, 0f };
        (await Should.ThrowAsync<ArgumentException>(() =>
            session.VectorSearchAsync<SearchableNote>(x => x.Embedding, tooShort))).Message.ShouldContain("declares 3");
    }

    // Which tables there are is not known yet while the store is being configured
    [Theory]
    [InlineData(1u, true)]
    [InlineData(1u, false)]
    [InlineData(SearchableNoteProjection.WhicheverIsServed, true)]
    [InlineData(SearchableNoteProjection.WhicheverIsServed, false)]
    public async Task a_vector_index_goes_with_every_version_in_any_order(uint prior, bool isFirst)
    {
        var token = TestContext.Current.CancellationToken;
        await using (var release1 = store(1, null))
        {
            await release1.Advanced.Clean.CompletelyRemoveAllAsync(token);
            await release1.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            await using var writing = release1.LightweightSession();
            writing.Events.StartStream(Guid.NewGuid(), new SearchableNoteWritten("a note about boats"));
            await writing.SaveChangesAsync(token);
            await catchUp(release1);
        }

        await using var release2 = store(2, prior);
        await release2.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await release2.Storage.Database.AssertDatabaseMatchesConfigurationAsync(token);
        (await search(release2)).ShouldBe("release 1");

        await using var session = release2.QuerySession();
        (await session.QueryAsync<string>(
                "select indexname from pg_indexes where schemaname = 'pgvector_two_versions' and indexname like '%embedding%' order by 1",
                token))
            .ShouldBe(["idx_mt_doc_searchablenote_2_embedding_cosine", "idx_mt_doc_searchablenote_embedding_cosine"]);

        DocumentStore store(uint version, uint? priorVersion) => DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = "pgvector_two_versions";
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.UsePgVector();
            if (isFirst) opts.VectorIndex<SearchableNote>(x => x.Embedding, 3);
            opts.Projections.Add(new SearchableNoteProjection($"release {version}", version, priorVersion),
                ProjectionLifecycle.Async);
            if (!isFirst) opts.VectorIndex<SearchableNote>(x => x.Embedding, 3);
        });
    }

    // Anything that asks for the mapping while the store is being configured has it built before the index is declared
    [Theory]
    [InlineData(null)]
    [InlineData(1u)]
    public async Task a_vector_index_on_a_mapping_that_was_built_before(uint? prior)
    {
        var token = TestContext.Current.CancellationToken;
        await using var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = "pgvector_two_versions";
            opts.UsePgVector();
            opts.Projections.Add(new SearchableNoteProjection("release 2", 2, prior), ProjectionLifecycle.Async);
            ((IReadOnlyStoreOptions)opts).FindOrResolveDocumentType(typeof(SearchableNote));
            opts.VectorIndex<SearchableNote>(x => x.Embedding, 3);
        });
        await store.Advanced.Clean.CompletelyRemoveAllAsync(token);
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        string[] expected = prior == null
            ? ["idx_mt_doc_searchablenote_2_embedding_cosine"]
            : ["idx_mt_doc_searchablenote_2_embedding_cosine", "idx_mt_doc_searchablenote_embedding_cosine"];
        await using var session = store.QuerySession();
        (await session.QueryAsync<string>(
                "select indexname from pg_indexes where schemaname = 'pgvector_two_versions' and indexname like '%embedding%' order by 1",
                token))
            .ShouldBe(expected);
    }

    [Fact]
    public async Task a_search_reads_the_version_of_the_session()
    {
        var token = TestContext.Current.CancellationToken;
        await using (var release1 = storeFor(new SearchableNoteProjection("release 1", 1)))
        {
            await release1.Advanced.Clean.CompletelyRemoveAllAsync(token);
            await release1.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            await using var session = release1.LightweightSession();
            session.Events.StartStream(Guid.NewGuid(), new SearchableNoteWritten("a note about boats"));
            await session.SaveChangesAsync(token);
            await catchUp(release1);
        }

        await using var store = storeFor(new SearchableNoteProjection("release 2", 2, 1));
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        (await search(store)).ShouldBe("release 1");
        await Should.ThrowAsync<ProjectionVersionNotReadyException>(() =>
            search(store, ProjectionVersionSelector.New("SearchableNote")));

        await catchUp(store);

        (await search(store)).ShouldBe("release 1");
        (await search(store, ProjectionVersionSelector.New("SearchableNote"))).ShouldBe("release 2");
    }

    private static async Task catchUp(DocumentStore store)
    {
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.CatchUpAsync(TestContext.Current.CancellationToken);
    }

    // Both legs: by vector alone, and together with the full text
    private static async Task<string> search(DocumentStore store, params ProjectionVersionSelector[] versions)
    {
        var options = new SessionOptions();
        foreach (var version in versions) options.ProjectionVersions.Add(version);
        await using var session = store.QuerySession(options);

        ReadOnlyMemory<float> vector = new[] { 1f, 0f, 0f };
        var token = TestContext.Current.CancellationToken;

        var nearest = await session.VectorSearchAsync<SearchableNote>(x => x.Embedding, vector, 5,
            Neutral.DistanceFunction.Cosine, token);
        var hybrid = await session.HybridSearchAsync<SearchableNote>(x => x.Embedding, "boats", vector, 5, token: token);

        var writtenBy = nearest.ShouldHaveSingleItem().WrittenBy;
        hybrid.ShouldHaveSingleItem().WrittenBy.ShouldBe(writtenBy);
        return writtenBy;
    }
}

public record SearchableNoteWritten(string Text);

public class SearchableNote
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
    public float[] Embedding { get; set; } = [];
    public string WrittenBy { get; set; } = "";
}

public partial class SearchableNoteProjection: SingleStreamProjection<SearchableNote, Guid>
{
    public const uint WhicheverIsServed = 0;

    private readonly string _release;

    public SearchableNoteProjection(string release, uint version, uint? priorVersion = null)
    {
        _release = release;
        Name = "SearchableNote";
        Version = version;
        if (priorVersion == WhicheverIsServed) KeepPriorVersion();
        else if (priorVersion is { } prior) KeepPriorVersion(prior);
    }

    public override SearchableNote? Evolve(SearchableNote? snapshot, Guid id, IEvent e) => new()
    {
        Id = id, Text = ((SearchableNoteWritten)e.Data).Text, Embedding = [1f, 0f, 0f], WrittenBy = _release
    };
}
