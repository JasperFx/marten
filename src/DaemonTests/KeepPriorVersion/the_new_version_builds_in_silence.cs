using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.Aggregations;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Services;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: as long as the prior version is registered, it is the only one with side effects
/// </summary>
public class the_new_version_builds_in_silence: KeepPriorVersionContext
{
    private readonly Guid _stream = Guid.NewGuid();

    [Fact]
    public async Task no_side_effect_happens_twice()
    {
        var outbox = new RecordingMessageOutbox();
        var listener = new RecordingListener();

        StoreOptions(opts => opts.Projections.Add(new AnnouncingProjection(), ProjectionLifecycle.Async));
        await Append(_stream, new Counted(1), new Counted(2));
        await CatchUp();
        await CatchUp(); // the event it appended itself

        NextRelease(opts =>
        {
            var projection = new AnnouncingProjection { Version = 2 };
            projection.KeepPriorVersion(1);
            opts.Projections.Add(projection, ProjectionLifecycle.Async);
            opts.Events.MessageOutbox = outbox;
            opts.Projections.AsyncListeners.Add(listener);
        });

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(20.Seconds());

        // History was reprocessed for version 2 only
        outbox.Batches.SelectMany(x => x.Messages).ShouldBeEmpty();
        listener.Committed.ShouldBeEmpty();

        for (var i = 0; i < 3; i++)
        {
            await Append(_stream, new Counted(10));
            await daemon.WaitForNonStaleData(20.Seconds());
        }

        await daemon.StopAllAsync();

        await using var session = theStore.QuerySession();
        var announced = (await session.Events.FetchStreamAsync(_stream)).Select(x => x.Data).OfType<Announced>()
            .Select(x => x.Total).ToArray();

        outbox.Batches.SelectMany(x => x.Messages).Select(x => ((Announced)x.message).Total)
            .ShouldBe([13, 23, 33], ignoreOrder: true);
        announced.ShouldBe([3, 13, 23, 33]);
        listener.Committed.Count(x => x == 33).ShouldBe(1);

        // Both are there
        (await List($"select data ->> 'Total' from {SchemaName}.mt_doc_tally")).ShouldBe(["33"]);
        (await List($"select data ->> 'Total' from {SchemaName}.mt_doc_tally_2")).ShouldBe(["33"]);
    }
}

public record Announced(int Total);

public partial class AnnouncingProjection: SingleStreamProjection<Tally, Guid>
{
    public AnnouncingProjection()
    {
        Name = "Announcing";
    }

    public override Tally Evolve(Tally snapshot, Guid id, IEvent e)
    {
        snapshot ??= new Tally { Id = id };
        if (e.Data is Counted counted) snapshot.Total += counted.Amount;
        return snapshot;
    }

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<Tally> slice)
    {
        if (slice.Events().Any(x => x.Data is Counted))
        {
            slice.PublishMessage(new Announced(slice.Snapshot.Total));
            slice.AppendEvent(new Announced(slice.Snapshot.Total));
        }

        return ValueTask.CompletedTask;
    }
}

public class RecordingListener: IChangeListener
{
    public ConcurrentQueue<int> Committed { get; } = new();

    public Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
    {
        foreach (var tally in commit.Updated.Concat(commit.Inserted).OfType<Tally>()) Committed.Enqueue(tally.Total);
        return Task.CompletedTask;
    }

    public Task BeforeCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token) =>
        Task.CompletedTask;
}
