using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Archiving;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.Aggregations;

public record LampLit(string Name);

public record LampPolished;

public record LampBroken;

/// <summary>The projection doesn't take this one.</summary>
public record LampDusted;

public record LampSeen(string Name);

[JasperFx.Events.BinaryEvent]
public record LampPictured(string Name);

public record LampTag(string Value);

public class Lamp
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public partial class LampProjection: SingleStreamProjection<Lamp, Guid>
{
    private readonly Action<IEventSlice<Lamp>> _raise;

    public LampProjection(Action<IEventSlice<Lamp>> raise)
    {
        _raise = raise;
        IncludeType<LampLit>();
        IncludeType<LampPolished>();
        IncludeType<LampBroken>();
        IncludeType<Archived>();
    }

    public override Lamp? Evolve(Lamp? snapshot, Guid id, IEvent e)
    {
        switch (e.Data)
        {
            case LampLit lit:
                return new Lamp { Id = id, Name = lit.Name };
            case LampBroken:
                return null;
        }

        return snapshot;
    }

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<Lamp> slice)
    {
        if (slice.Events().Any(x => x.Data is LampLit or LampPolished or LampBroken or Archived)) _raise(slice);
        return ValueTask.CompletedTask;
    }
}

public class LampSerializer: JasperFx.Events.IEventBinarySerializer
{
    public byte[] Serialize(Type type, object data) => JsonSerializer.SerializeToUtf8Bytes(data, type);

    public object Deserialize(Type type, byte[] data) => JsonSerializer.Deserialize(data, type)!;
}

/// <summary>
/// marten#6549: an event that a projection raises gets its version from the database. Nothing else about it may change.
/// </summary>
public class what_a_raised_event_carries: OneOffConfigurationsContext
{
    private static readonly TimeSpan Behind = 1000.Days();
    private readonly Guid _lamp = Guid.NewGuid();

    private class SlowClock: TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.Subtract(Behind);
    }

    public static readonly MatrixTheoryData<EventAppendMode, bool> Streams = new(
        [EventAppendMode.Rich, EventAppendMode.Quick, EventAppendMode.QuickWithServerTimestamps], [true, false]);

    private async Task<IReadOnlyList<IEvent>> raiseAsync(EventAppendMode mode, bool newStream,
        Action<IEventSlice<Lamp>> raise, Action<StoreOptions>? configure = null, params object[] more)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Events.AddEventType<LampSeen>();
            opts.Projections.Add(new LampProjection(raise), ProjectionLifecycle.Async);
            configure?.Invoke(opts);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        if (newStream)
        {
            await appendAsync([new LampLit("Aladdin"), .. more]);
        }
        else
        {
            await appendAsync(new LampLit("Aladdin"));
            await daemon.WaitForNonStaleData(20.Seconds());
            await appendAsync(more.Length == 0 ? [new LampPolished()] : more);
        }

        await daemon.WaitForNonStaleData(20.Seconds());
        await using var query = theStore.QuerySession();
        return (await query.Events.QueryAllRawEvents().Where(x => x.StreamId == _lamp && x.MaybeArchived())
                .OrderBy(x => x.Version).ToListAsync(TestContext.Current.CancellationToken))
            .Where(x => x.Data is LampSeen or LampPictured).ToList();
    }

    private async Task appendAsync(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(_lamp, events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public async Task its_metadata(EventAppendMode mode, bool newStream)
    {
        var raised = await raiseAsync(mode, newStream, slice =>
        {
            slice.AppendEvent(new LampSeen("a"));
            var e = slice.RaisedEvents().Last();
            e.CorrelationId = "correlation";
            e.CausationId = "causation";
            e.UserName = "Jafar";
            e.SetHeader("wish", "three");
        }, opts => opts.Events.MetadataConfig.EnableAll());

        var last = raised[^1];
        last.CorrelationId.ShouldBe("correlation");
        last.CausationId.ShouldBe("causation");
        last.UserName.ShouldBe("Jafar");
        last.GetHeader("wish")?.ToString().ShouldBe("three");
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public async Task its_binary_data(EventAppendMode mode, bool newStream)
    {
        var raised = await raiseAsync(mode, newStream, slice => slice.AppendEvent(new LampPictured("a")), opts =>
        {
            opts.Events.DefaultBinarySerializer = new LampSerializer();
            opts.Events.AddEventType<LampPictured>();
        });

        raised[^1].Data.ShouldBe(new LampPictured("a"));
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public Task its_tags_in_tag_tables(EventAppendMode mode, bool newStream)
        => tagsAsync(mode, newStream, DcbStorageMode.TagTables);

    [Theory]
    [MemberData(nameof(Streams))]
    public Task its_tags_in_hstore(EventAppendMode mode, bool newStream)
        => tagsAsync(mode, newStream, DcbStorageMode.HStore);

    private async Task tagsAsync(EventAppendMode mode, bool newStream, DcbStorageMode storage)
    {
        var tag = new LampTag(Guid.NewGuid().ToString());
        // HStore holds one tag of each type
        LampTag[] all = storage == DcbStorageMode.HStore ? [tag] : [tag, new LampTag(Guid.NewGuid().ToString())];
        var raised = await raiseAsync(mode, newStream, slice =>
        {
            slice.AppendEvent(new LampSeen("a"));
            slice.RaisedEvents().Last().WithTag([.. all]);
        }, opts =>
        {
            opts.Events.DcbStorageMode = storage;
            opts.Events.RegisterTagType<LampTag>("lamp");
        });
        raised.ShouldNotBeEmpty();

        await using var session = theStore.LightweightSession();
        foreach (var each in all)
        {
            var tagged = await session.Events.QueryByTagsAsync(new EventTagQuery().Or<LampTag>(each),
                TestContext.Current.CancellationToken);
            tagged.Select(x => x.Id).ShouldBe(raised.Select(x => x.Id));
        }
    }

    // mt_quick_append_events takes one tag of each type for an event
    [Theory]
    [InlineData(EventAppendMode.Rich)]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task its_second_tag_of_a_type_in_an_older_stream(EventAppendMode mode)
    {
        var second = new LampTag(Guid.NewGuid().ToString());
        var raised = await raiseAsync(mode, false, slice =>
        {
            slice.AppendEvent(new LampSeen("a"));
            slice.RaisedEvents().Last().WithTag(new LampTag(Guid.NewGuid().ToString()), second);
        }, opts => opts.Events.RegisterTagType<LampTag>("lamp"));

        await using var session = theStore.LightweightSession();
        (await session.Events.QueryByTagsAsync(new EventTagQuery().Or<LampTag>(second),
            TestContext.Current.CancellationToken)).Select(x => x.Id).ShouldContain(raised[^1].Id);
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public async Task its_timestamp_from_the_clock_of_the_store(EventAppendMode mode, bool newStream)
    {
        var raised = await raiseAsync(mode, newStream, slice =>
        {
            slice.AppendEvent(new LampSeen("a"));
            slice.RaisedEvents().Last().Timestamp = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        }, opts => opts.Events.TimeProvider = new SlowClock());

        // An older stream goes through mt_quick_append_events, which only takes timestamps in one of the modes
        var clock = newStream || mode == EventAppendMode.QuickWithServerTimestamps ? Behind : TimeSpan.Zero;
        raised[^1].Timestamp.ShouldBe(DateTimeOffset.UtcNow.Subtract(clock), 5.Minutes());
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public async Task when_its_document_is_deleted(EventAppendMode mode, bool newStream)
    {
        var raised = await raiseAsync(mode, newStream, slice => slice.AppendEvent(new LampSeen("a")), null, new LampBroken());

        // Side effects don't run for a document that came and went within one page
        raised.Count.ShouldBe(newStream ? 0 : 2);
    }

    [Theory]
    [InlineData(EventAppendMode.Rich)]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task when_its_new_stream_is_archived_in_the_same_page(EventAppendMode mode)
        => (await raiseAsync(mode, true, slice => slice.AppendEvent(new LampSeen("a")), null, new Archived("done")))
            .Select(x => x.Version).ShouldBe([3L]);

    [Theory]
    [MemberData(nameof(Streams))]
    public async Task without_metadata_when_its_columns_are_there(EventAppendMode mode, bool newStream)
    {
        var raised = await raiseAsync(mode, newStream, slice => slice.AppendEvent(new LampSeen("a")),
            opts => opts.Events.MetadataConfig.EnableAll());

        raised.ShouldNotBeEmpty();
        raised[^1].UserName.ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public async Task with_partitions_for_archived_streams(EventAppendMode mode, bool newStream)
    {
        var raised = await raiseAsync(mode, newStream, slice => slice.AppendEvent(new LampSeen("a")),
            opts => opts.Events.UseArchivedStreamPartitioning = true);

        raised.Select(x => x.Version).ShouldBe(newStream ? [2L] : [2L, 4L]);
    }

    /// <summary>
    /// Other sessions append to the same streams while the projection raises events in them.
    /// </summary>
    [Theory]
    [InlineData(EventAppendMode.Rich)]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task while_others_append_to_the_same_streams(EventAppendMode mode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Events.AddEventType<LampSeen>();
            opts.Projections.Add(new LampProjection(slice => slice.AppendEvent(new LampSeen("a"))),
                ProjectionLifecycle.Async);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        // Each session appends to two streams, half of them in the opposite order
        var pairs = Enumerable.Range(0, 60).Select(_ => new[] { Guid.NewGuid(), Guid.NewGuid() }).ToArray();
        await Parallel.ForEachAsync(pairs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (pair, token) =>
        {
            await using (var session = theStore.LightweightSession())
            {
                foreach (var lamp in pair) session.Events.Append(lamp, new LampLit("Aladdin"));
                await session.SaveChangesAsync(token);
            }

            for (var i = 0; i < 15; i++)
            {
                // The projection doesn't take this one. Under Rich an append can lose the race for the version.
                for (var attempt = 0;; attempt++)
                {
                    await using var session = theStore.LightweightSession();
                    foreach (var lamp in i % 2 == 0 ? pair : pair.Reverse()) session.Events.Append(lamp, new LampDusted());
                    try
                    {
                        await session.SaveChangesAsync(token);
                        break;
                    }
                    catch (Exception e) when (attempt < 20 && e is EventStreamUnexpectedMaxEventIdException
                                                  or ConcurrencyException or Marten.Exceptions.MartenCommandException)
                    {
                    }
                }
            }
        });

        await daemon.WaitForNonStaleData(30.Seconds());
        daemon.StatusFor("Lamp:All").ShouldBe(AgentStatus.Running);

        await using var query = theStore.QuerySession();
        foreach (var lamp in pairs.SelectMany(x => x))
        {
            var stream = await query.Events.FetchStreamAsync(lamp, token: TestContext.Current.CancellationToken);
            stream.Count(x => x.Data is LampSeen).ShouldBe(1);
            stream.Select(x => x.Version).ShouldBe(Enumerable.Range(1, 17).Select(x => (long)x));
            stream.Select(x => x.Sequence).ShouldBeInOrder(SortDirection.Ascending);
            (await query.Events.FetchStreamStateAsync(lamp, TestContext.Current.CancellationToken))
                .ShouldNotBeNull().Version.ShouldBe(17);
        }
    }
}
