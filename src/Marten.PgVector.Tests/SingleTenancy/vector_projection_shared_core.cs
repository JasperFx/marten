using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Vectors;
using Marten.PgVector.Projection;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;
using Neutral = JasperFx.Events.Vectors;

namespace Marten.PgVector.Tests.SingleTenancy;

/// <summary>
///     ⚠️ <b>The measurement that had to happen before adopting
///     <see cref="Neutral.VectorEmbeddingPlan{TId}" />, because getting it wrong costs a customer
///     money rather than correctness.</b> The stored content hash is what decides whether the
///     embedding model is called at all. If the shared spelling and Marten's differ, every hash on
///     disk reads as "changed" and an entire corpus is re-embedded once, at the provider's meter, for
///     no change in content.
/// </summary>
public class content_hash_spelling
{
    /// <summary>The pre-9.37 Marten spelling, reproduced exactly.</summary>
    private static string MartensOldHash(string content)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    /// <summary>
    ///     ⚠️ <b>They DIFFER, and the difference is the case of the hex.</b> Marten used
    ///     <c>Convert.ToHexString</c> (uppercase); the shared plan uses <c>Convert.ToHexStringLower</c>.
    ///     Same SHA-256, same bytes, different string — so a byte-for-byte comparison of the two finds
    ///     every document changed.
    /// </summary>
    [Fact]
    public void marten_hashed_the_same_bytes_in_a_different_case()
    {
        const string content = "A fantastic widget for all purposes";

        var shared = Neutral.VectorEmbeddingPlan<Guid>.HashOf(content);
        var marten = MartensOldHash(content);

        shared.ShouldNotBe(marten);
        shared.ShouldBe(marten.ToLowerInvariant());
        shared.ShouldBe(shared.ToLowerInvariant());
    }
}

public record MemoWritten(Guid MemoId, string Body);

public record MemoRetracted(Guid MemoId);

public record NoteWritten(string NoteKey, string Body);

public record NoteTitled(string NoteKey, string Title);

/// <summary>A provider that counts, so a test can assert the model was NOT called.</summary>
public class CountingEmbeddingProvider: Neutral.IEmbeddingProvider
{
    public int Dimensions => 3;

    public int Calls { get; private set; }

    public int TextsEmbedded { get; private set; }

    public Task<ReadOnlyMemory<float>[]> GenerateEmbeddingsAsync(string[] texts, CancellationToken ct = default)
    {
        Calls++;
        TextsEmbedded += texts.Length;

        return Task.FromResult(texts
            .Select(text =>
            {
                var hash = Math.Abs(text.GetHashCode());
                return (ReadOnlyMemory<float>)new[]
                {
                    (float)Math.Sin(hash), (float)Math.Cos(hash), (float)Math.Sin(hash * 2)
                };
            })
            .ToArray());
    }
}

public class MemoVectorProjection(Neutral.IEmbeddingProvider provider)
    : VectorProjection("memo_vectors", provider)
{
    protected override void Configure(VectorProjectionMapping map)
    {
        map.Map<MemoWritten>(e => e.Body, e => e.MemoId);
        map.Delete<MemoRetracted>(e => e.MemoId);
    }
}

#region sample_pgvector_generic_vector_projection

/// <summary>
///     Keyed on the stream KEY rather than a Guid, which the pre-9.37 projection could not express at
///     all — its id was hardcoded to <see cref="Guid" /> (marten#5424).
/// </summary>
public class NoteVectorProjection(Neutral.IEmbeddingProvider provider)
    : VectorProjection<string>("note_vectors", provider)
{
    protected override void Configure(Neutral.VectorProjectionMap<string> map)
    {
        // The shared map's selector sees the IEvent<T> wrapper, so stream identity and metadata are
        // in reach as well as the body.
        map.Map<NoteWritten>(e => e.Data.Body, e => e.Data.NoteKey);
    }
}

#endregion

#region sample_pgvector_map_from_aggregate

public class Note
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";

    public void Apply(NoteWritten e) => Body = e.Body;
    public void Apply(NoteTitled e) => Title = e.Title;
}

/// <summary>
///     ⚠️ A content selector that sees only one event cannot keep an embedding correct across a
///     partial-update event: given <c>NoteTitled</c>, returning the new title re-embeds the note
///     without its body, and returning null leaves the embedding stale. Building the text from the
///     aggregate's CURRENT STATE is the third answer.
/// </summary>
public class NoteAggregateVectorProjection(Neutral.IEmbeddingProvider provider)
    : VectorProjection<string>("note_aggregate_vectors", provider)
{
    protected override void Configure(Neutral.VectorProjectionMap<string> map)
    {
        map.MapFromAggregate<Note>(
            note => $"{note.Title} {note.Body}".Trim(),
            (typeof(NoteWritten), e => e.StreamKey!),
            (typeof(NoteTitled), e => e.StreamKey!));
    }
}

#endregion

/// <summary>
///     <see cref="VectorProjection{TId}" /> over <see cref="Neutral.VectorProjectionMap{TId}" /> and
///     <see cref="Neutral.VectorEmbeddingPlan{TId}" /> (jasperfx#841), and the four defects the shared
///     versions do not have.
/// </summary>
[Collection("Marten.PgVector")]
public class vector_projection_shared_core: IAsyncLifetime
{
    private DocumentStore _store = null!;
    private CountingEmbeddingProvider _provider = null!;
    private MemoVectorProjection _memos = null!;

    public async ValueTask InitializeAsync()
    {
        _provider = new CountingEmbeddingProvider();
        _memos = new MemoVectorProjection(_provider);
        var notes = new NoteVectorProjection(_provider);

        _store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = "pgvector_shared_core";
            opts.Events.DatabaseSchemaName = "pgvector_shared_core";
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.UsePgVector();

            opts.Events.StreamIdentity = StreamIdentity.AsString;

            opts.Projections.Add(notes, ProjectionLifecycle.Inline);

            opts.Storage.ExtendedSchemaObjects.Add(_memos.BuildTable("pgvector_shared_core"));
            opts.Storage.ExtendedSchemaObjects.Add(notes.BuildTable("pgvector_shared_core"));
        });

        await _store.Advanced.Clean.CompletelyRemoveAllAsync();
        await _store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public ValueTask DisposeAsync()
    {
        _store?.Dispose();
        return default;
    }

    /// <summary>
    ///     ⚠️ <b>The adoption is free rather than a re-embedding bill.</b> A row written by the
    ///     pre-9.37 projection carries an UPPERCASE hash. The projection normalises what it reads, so
    ///     unchanged content still matches and the model is not called — which is the difference
    ///     between adopting the shared plan and re-embedding a customer's whole corpus once.
    /// </summary>
    [Fact]
    public async Task an_uppercase_hash_written_by_the_old_projection_still_counts_as_unchanged()
    {
        var memoId = Guid.NewGuid();
        const string body = "A fantastic widget for all purposes";

        await using (var seeding = _store.LightweightSession())
        {
            // Exactly what the pre-9.37 projection wrote: uppercase hex.
            seeding.QueueSqlCommand(
                "insert into pgvector_shared_core.memo_vectors "
                + "(id, embedding, content_text, content_hash, last_updated) "
                + "values (?, '[0,0,0]'::vector(3), ?, ?, now())",
                memoId,
                body,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))));

            await seeding.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var session = _store.LightweightSession();
        await _memos.ApplyAsync(
            session,
            [Event(new MemoWritten(memoId, body))],
            TestContext.Current.CancellationToken);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        _provider.Calls.ShouldBe(0);
    }

    /// <summary>
    ///     ⚠️ <b>The write is queued on the session's unit of work, not executed on a connection of
    ///     the projection's own</b> (marten#5421). The old projection opened its own connection and
    ///     committed immediately, so an embedding survived a page the daemon rolled back — leaving the
    ///     index describing events the store does not have.
    /// </summary>
    [Fact]
    public async Task the_embedding_is_written_in_the_sessions_transaction()
    {
        var memoId = Guid.NewGuid();

        await using var session = _store.LightweightSession();
        await _memos.ApplyAsync(
            session,
            [Event(new MemoWritten(memoId, "a memo worth embedding"))],
            TestContext.Current.CancellationToken);

        // Nothing is committed yet, because the upsert is an operation in the unit of work.
        (await CountMemoRowsAsync()).ShouldBe(0);

        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        (await CountMemoRowsAsync()).ShouldBe(1);
    }

    /// <summary>
    ///     A projection that declares nothing would read every event and write nothing, which the
    ///     shared map asks a store to refuse rather than run.
    /// </summary>
    [Fact]
    public void a_projection_with_no_mappings_is_refused()
    {
        var ex = Should.Throw<InvalidOperationException>(() => new EmptyVectorProjection(_provider));
        ex.Message.ShouldContain("declared no mappings");
    }

    private static IEvent Event<T>(T data) where T : notnull
        => new Event<T>(data) { Id = Guid.NewGuid(), StreamId = Guid.NewGuid(), Sequence = 1, Version = 1 };

    private async Task<int> CountMemoRowsAsync()
    {
        await using var session = _store.QuerySession();
        await using var conn = session.Database.CreateConnection();
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select count(*) from pgvector_shared_core.memo_vectors";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    private async Task<string?> ContentTextAsync(string table, string id)
    {
        await using var session = _store.QuerySession();
        await using var conn = session.Database.CreateConnection();
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select content_text from pgvector_shared_core.{table} where id = $1";
        cmd.Parameters.Add(new Npgsql.NpgsqlParameter { Value = id });
        return (string?)await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }
}

public class EmptyVectorProjection(Neutral.IEmbeddingProvider provider)
    : VectorProjection("empty_vectors", provider)
{
    protected override void Configure(VectorProjectionMapping map)
    {
    }
}
