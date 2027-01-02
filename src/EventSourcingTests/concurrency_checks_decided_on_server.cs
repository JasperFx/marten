#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using Marten;
using Marten.Services;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests;

public class RoundTripDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public class OptimisticRoundTripDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public class RevisionedRoundTripDoc: IRevisioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int Version { get; set; }
}

/// <summary>
///     marten#6564: with <see cref="AdvancedOptions.DecideConcurrencyChecksOnServer" />, the checks Marten made in C#
///     are raised by PostgreSQL, so those saves send their COMMIT with their writes. Every refusal must still roll
///     back the whole save and surface the same exception type as with the setting off.
/// </summary>
public class concurrency_checks_decided_on_server: OneOffConfigurationsContext
{
    private readonly WriteBatchRecorder _recorder = new();

    private void configure(bool decideOnServer, Action<StoreOptions>? configure = null)
    {
        StoreOptions(opts =>
        {
            opts.Advanced.DecideConcurrencyChecksOnServer = decideOnServer;
            opts.Schema.For<OptimisticRoundTripDoc>().UseOptimisticConcurrency(true);
            opts.Schema.For<RevisionedRoundTripDoc>().UseNumericRevisions(true);
            configure?.Invoke(opts);
        });
    }

    private IDocumentSession open()
    {
        var session = theStore.LightweightSession();
        session.Logger = _recorder;
        return session;
    }

    private async Task<bool> existsAsync<T>(Guid id) where T : class
    {
        await using var query = theStore.QuerySession();
        return await query.LoadAsync<T>(id) != null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_insert_commits_with_its_writes_only_when_decided_on_server(bool decideOnServer)
    {
        configure(decideOnServer);

        await using var session = open();
        var doc = new RoundTripDoc { Id = Guid.NewGuid() };
        session.Insert(doc);
        await session.SaveChangesAsync();

        _recorder.LastWriteCommittedWithIt.ShouldBe(decideOnServer);
        (await existsAsync<RoundTripDoc>(doc.Id)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_insert_of_a_taken_id_refuses_the_whole_save(bool decideOnServer)
    {
        configure(decideOnServer);
        var taken = new RoundTripDoc { Id = Guid.NewGuid() };
        await using (var first = theStore.LightweightSession())
        {
            first.Store(taken);
            await first.SaveChangesAsync();
        }

        var other = new RoundTripDoc { Id = Guid.NewGuid() };
        await using var session = open();
        session.Store(other);
        session.Insert(new RoundTripDoc { Id = taken.Id });

        var ex = await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());
        ex.GetType().Name.ShouldBe("DocumentAlreadyExistsException");
        (await existsAsync<RoundTripDoc>(other.Id)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_update_of_a_missing_document_refuses_the_whole_save(bool decideOnServer)
    {
        configure(decideOnServer);

        var other = new RoundTripDoc { Id = Guid.NewGuid() };
        await using var session = open();
        session.Store(other);
        session.Update(new RoundTripDoc { Id = Guid.NewGuid() });

        var ex = await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());
        ex.GetType().Name.ShouldBe("NonExistentDocumentException");
        (await existsAsync<RoundTripDoc>(other.Id)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_lost_optimistic_concurrency_check_refuses_the_whole_save(bool decideOnServer)
    {
        configure(decideOnServer);
        var doc = new OptimisticRoundTripDoc { Id = Guid.NewGuid() };
        await using (var first = theStore.LightweightSession())
        {
            first.Store(doc);
            await first.SaveChangesAsync();
        }

        await using var stale = open();
        var staleCopy = await stale.LoadAsync<OptimisticRoundTripDoc>(doc.Id);

        await using (var winner = theStore.LightweightSession())
        {
            var copy = await winner.LoadAsync<OptimisticRoundTripDoc>(doc.Id);
            copy!.Name = "winner";
            winner.Store(copy);
            await winner.SaveChangesAsync();
        }

        var other = new RoundTripDoc { Id = Guid.NewGuid() };
        staleCopy!.Name = "loser";
        stale.Store(staleCopy);
        stale.Store(other);

        await Should.ThrowAsync<ConcurrencyException>(() => stale.SaveChangesAsync());
        (await existsAsync<RoundTripDoc>(other.Id)).ShouldBeFalse();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<OptimisticRoundTripDoc>(doc.Id))!.Name.ShouldBe("winner");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_winning_optimistic_save_commits_with_its_writes_only_when_decided_on_server(bool decideOnServer)
    {
        configure(decideOnServer);
        var doc = new OptimisticRoundTripDoc { Id = Guid.NewGuid() };
        await using (var first = theStore.LightweightSession())
        {
            first.Store(doc);
            await first.SaveChangesAsync();
        }

        await using var session = open();
        var copy = await session.LoadAsync<OptimisticRoundTripDoc>(doc.Id);
        copy!.Name = "changed";
        session.Store(copy);
        await session.SaveChangesAsync();

        _recorder.LastWriteCommittedWithIt.ShouldBe(decideOnServer);
    }

    // The one difference: PostgreSQL stops at the first refusal, so a save with several reports only that one
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task several_lost_checks_in_one_save_report_all_of_them_only_when_decided_in_code(bool decideOnServer)
    {
        configure(decideOnServer);
        var docs = new[] { new OptimisticRoundTripDoc { Id = Guid.NewGuid() }, new OptimisticRoundTripDoc { Id = Guid.NewGuid() } };
        await using (var first = theStore.LightweightSession())
        {
            first.Store(docs);
            await first.SaveChangesAsync();
        }

        await using var stale = open();
        var staleCopies = new[]
        {
            (await stale.LoadAsync<OptimisticRoundTripDoc>(docs[0].Id))!,
            (await stale.LoadAsync<OptimisticRoundTripDoc>(docs[1].Id))!
        };

        await using (var winner = theStore.LightweightSession())
        {
            foreach (var doc in docs)
            {
                var copy = await winner.LoadAsync<OptimisticRoundTripDoc>(doc.Id);
                copy!.Name = "winner";
                winner.Store(copy);
            }

            await winner.SaveChangesAsync();
        }

        foreach (var copy in staleCopies) copy.Name = "loser";
        stale.Store(staleCopies);

        var ex = await Should.ThrowAsync<Exception>(() => stale.SaveChangesAsync());
        if (decideOnServer)
        {
            ex.ShouldBeOfType<ConcurrencyException>();
        }
        else
        {
            ex.ShouldBeOfType<AggregateException>().InnerExceptions.Count.ShouldBe(2);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_stale_numeric_revision_refuses_the_whole_save(bool decideOnServer)
    {
        configure(decideOnServer);
        var doc = new RevisionedRoundTripDoc { Id = Guid.NewGuid() };
        await using (var first = theStore.LightweightSession())
        {
            first.Store(doc);
            await first.SaveChangesAsync();
        }

        await using (var winner = theStore.LightweightSession())
        {
            var copy = await winner.LoadAsync<RevisionedRoundTripDoc>(doc.Id);
            winner.UpdateRevision(copy!, copy!.Version + 1);
            await winner.SaveChangesAsync();
        }

        var other = new RoundTripDoc { Id = Guid.NewGuid() };
        await using var session = open();
        session.UpdateRevision(new RevisionedRoundTripDoc { Id = doc.Id, Name = "stale" }, 2);
        session.Store(other);

        await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync());
        (await existsAsync<RoundTripDoc>(other.Id)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_rich_append_with_a_stale_expected_version_refuses_the_whole_save(bool decideOnServer)
    {
        configure(decideOnServer, opts => opts.Events.AppendMode = EventAppendMode.Rich);

        var streamId = Guid.NewGuid();
        await using (var first = theStore.LightweightSession())
        {
            first.Events.StartStream(streamId, new TripStarted("one"));
            await first.SaveChangesAsync();
        }

        // Fetched at version 1, then someone else appends
        await using var session = open();
        var stream = await session.Events.FetchForWriting<RichTrip>(streamId);

        await using (var winner = theStore.LightweightSession())
        {
            winner.Events.Append(streamId, new TripMoved(1));
            await winner.SaveChangesAsync();
        }

        var other = new RoundTripDoc { Id = Guid.NewGuid() };
        stream.AppendOne(new TripMoved(2));
        session.Store(other);

        var ex = await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());
        ex.GetType().Name.ShouldBe("EventStreamUnexpectedMaxEventIdException");
        (await existsAsync<RoundTripDoc>(other.Id)).ShouldBeFalse();

        await using var query = theStore.QuerySession();
        (await query.Events.FetchStreamStateAsync(streamId))!.Version.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_rich_append_commits_with_its_writes_only_when_decided_on_server(bool decideOnServer)
    {
        configure(decideOnServer, opts => opts.Events.AppendMode = EventAppendMode.Rich);

        var streamId = Guid.NewGuid();
        await using (var first = theStore.LightweightSession())
        {
            first.Events.StartStream(streamId, new TripStarted("one"));
            await first.SaveChangesAsync();
        }

        await using var session = open();
        session.Events.Append(streamId, new TripMoved(1));
        await session.SaveChangesAsync();

        _recorder.LastWriteCommittedWithIt.ShouldBe(decideOnServer);

        await using var query = theStore.QuerySession();
        (await query.Events.FetchStreamStateAsync(streamId))!.Version.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_new_stream_in_quick_mode_commits_with_its_writes_only_when_decided_on_server(bool decideOnServer)
    {
        configure(decideOnServer, opts => opts.Events.AppendMode = EventAppendMode.Quick);

        await using var session = open();
        var streamId = session.Events.StartStream(new TripStarted("one"), new TripMoved(1)).Id;
        await session.SaveChangesAsync();

        _recorder.LastWriteCommittedWithIt.ShouldBe(decideOnServer);

        await using var query = theStore.QuerySession();
        var events = await query.Events.FetchStreamAsync(streamId);
        events.Count.ShouldBe(2);
        events.All(x => x.Sequence > 0).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_save_of_several_pages_is_all_or_nothing(bool decideOnServer)
    {
        configure(decideOnServer, opts => opts.UpdateBatchSize = 3);

        var taken = new RoundTripDoc { Id = Guid.NewGuid() };
        await using (var first = theStore.LightweightSession())
        {
            first.Store(taken);
            await first.SaveChangesAsync();
        }

        var others = Enumerable.Range(0, 7).Select(_ => new RoundTripDoc { Id = Guid.NewGuid() }).ToArray();
        await using var session = open();
        session.Store(others);

        // On the last page
        session.Insert(new RoundTripDoc { Id = taken.Id });

        var ex = await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());
        ex.GetType().Name.ShouldBe("DocumentAlreadyExistsException");
        foreach (var other in others) (await existsAsync<RoundTripDoc>(other.Id)).ShouldBeFalse();

        // And a good one: the last page carries the COMMIT when decided on server
        await using var good = open();
        good.Store(Enumerable.Range(0, 7).Select(_ => new RoundTripDoc { Id = Guid.NewGuid() }).ToArray());
        await good.SaveChangesAsync();
        _recorder.LastWriteCommittedWithIt.ShouldBe(decideOnServer);
    }

    [Fact]
    public async Task the_commit_can_be_kept_out_of_the_write_batch()
    {
        StoreOptions(opts => opts.Advanced.CommitInWriteBatch = false);

        await using var session = open();
        session.Store(new RoundTripDoc { Id = Guid.NewGuid() });
        await session.SaveChangesAsync();

        _recorder.LastWriteCommittedWithIt.ShouldBe(false);
    }

    [Fact]
    public async Task a_store_commits_with_its_writes_by_default()
    {
        StoreOptions(_ => { });

        await using var session = open();
        session.Store(new RoundTripDoc { Id = Guid.NewGuid() });
        await session.SaveChangesAsync();

        _recorder.LastWriteCommittedWithIt.ShouldBe(true);
    }

    private class WriteBatchRecorder: IMartenSessionLogger
    {
        /// <summary>Whether the last batch that wrote ended with the COMMIT.</summary>
        public bool? LastWriteCommittedWithIt { get; private set; }

        private void record(NpgsqlBatch batch)
        {
            var writes = batch.BatchCommands.Cast<NpgsqlBatchCommand>().Any(x =>
                x.CommandText.Contains("insert into", StringComparison.OrdinalIgnoreCase) ||
                x.CommandText.Contains("update ", StringComparison.OrdinalIgnoreCase));
            if (writes) LastWriteCommittedWithIt = batch.BatchCommands[^1].CommandText.Trim() == "commit";
        }

        public void LogSuccess(NpgsqlCommand command) { }
        public void LogFailure(NpgsqlCommand command, Exception ex) { }
        public void LogSuccess(NpgsqlBatch batch) => record(batch);
        public void LogFailure(NpgsqlBatch batch, Exception ex) => record(batch);
        public void LogFailure(Exception ex, string message) { }
        public void RecordSavedChanges(IDocumentSession session, IChangeSet commit) { }
        public void OnBeforeExecute(NpgsqlCommand command) { }
        public void OnBeforeExecute(NpgsqlBatch batch) { }
    }
}

public partial class RichTrip
{
    public Guid Id { get; set; }
    public int Miles { get; set; }
    public void Apply(TripStarted _) { }
    public void Apply(TripMoved e) => Miles += e.Miles;
}
