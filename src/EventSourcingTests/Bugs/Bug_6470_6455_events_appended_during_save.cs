using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

public record Bug6470Triggered(Guid Other);

public partial class Bug6470StartsAStream: EventProjection
{
    public void Project(IEvent<Bug6470Triggered> e, IDocumentOperations ops)
    {
        ops.Events.StartStream(e.Data.Other, new BEvent());
    }
}

public class Bug6455AppendingListener: DocumentSessionListenerBase
{
    public Guid AppendTo { get; set; }
    public Guid StartNew { get; set; }

    public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
    {
        if (AppendTo != Guid.Empty) session.Events.Append(AppendTo, new BEvent());
        if (StartNew != Guid.Empty) session.Events.StartStream(StartNew, new CEvent());

        session.CausationId = "listener-cause";
        session.LastModifiedBy = "listener-user";

        return Task.CompletedTask;
    }
}

/// <summary>
///     #6470: an inline projection that started a stream lost the event with no error. #6455: a before-save listener
///     that appended events stored one with timestamp -infinity and no metadata, and a stream it started was lost.
///     Both are now refused with an <see cref="InvalidOperationException" /> that says what to do instead.
///     <see cref="IEventStoreOptions.RunBeforeSaveListenersBeforeEventProcessing" /> runs the before-save listeners
///     before Marten prepares the session's events (Fisher's order), so what a listener appends or sets is part of
///     the save.
/// </summary>
public class Bug_6470_6455_events_appended_during_save: OneOffConfigurationsContext
{
    [Theory]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    [InlineData(EventAppendMode.Rich)]
    public async Task an_inline_projection_that_starts_a_stream_is_refused(EventAppendMode mode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Projections.Add(new Bug6470StartsAStream(), ProjectionLifecycle.Inline);
        });

        var id = Guid.NewGuid();
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(id, new Bug6470Triggered(Guid.NewGuid()));

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => session.SaveChangesAsync());
        ex.Message.ShouldContain("inline projection", Case.Insensitive);
        ex.Message.ShouldContain(nameof(Bug6470StartsAStream));

        // nothing of the refused save was written
        await using var query = theStore.QuerySession();
        (await query.Events.FetchStreamStateAsync(id)).ShouldBeNull();
    }

    [Theory]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    [InlineData(EventAppendMode.Rich)]
    public async Task a_before_save_listener_that_appends_is_refused_by_default(EventAppendMode mode)
    {
        var listener = new Bug6455AppendingListener();
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Listeners.Add(listener);
        });

        var id = Guid.NewGuid();
        listener.AppendTo = id;

        await using var session = theStore.LightweightSession();
        session.Events.StartStream(id, new AEvent());

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => session.SaveChangesAsync());
        ex.Message.ShouldContain(nameof(IDocumentSessionListener.BeforeSaveChangesAsync));
        ex.Message.ShouldContain(nameof(IEventStoreOptions.RunBeforeSaveListenersBeforeEventProcessing));

        await using var query = theStore.QuerySession();
        (await query.Events.FetchStreamStateAsync(id)).ShouldBeNull();
    }

    [Fact]
    public async Task a_before_save_listener_that_starts_a_stream_is_refused_by_default()
    {
        var listener = new Bug6455AppendingListener { StartNew = Guid.NewGuid() };
        StoreOptions(opts => opts.Listeners.Add(listener));

        var id = Guid.NewGuid();
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(id, new AEvent());

        await Should.ThrowAsync<InvalidOperationException>(() => session.SaveChangesAsync());

        await using var query = theStore.QuerySession();
        (await query.Events.FetchStreamStateAsync(listener.StartNew)).ShouldBeNull();
    }

    [Theory]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.Rich)]
    public async Task opted_in_listeners_run_before_event_processing_and_their_events_are_written_whole(EventAppendMode mode)
    {
        var listener = new Bug6455AppendingListener();
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Events.RunBeforeSaveListenersBeforeEventProcessing = true;
            opts.Events.MetadataConfig.EnableAll();
            opts.Listeners.Add(listener);
        });

        var id = Guid.NewGuid();
        listener.AppendTo = id;
        listener.StartNew = Guid.NewGuid();

        await using (var session = theStore.LightweightSession())
        {
            session.CorrelationId = "trace-2";
            session.Events.StartStream(id, new AEvent());
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        var events = await query.Events.FetchStreamAsync(id);
        events.Count.ShouldBe(2);

        var appended = events.Last();
        appended.Data.ShouldBeOfType<BEvent>();
        appended.Version.ShouldBe(2);
        appended.Timestamp.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));
        appended.CorrelationId.ShouldBe("trace-2");
        appended.CausationId.ShouldBe("listener-cause");
        appended.UserName.ShouldBe("listener-user");

        // the session's own event carries what the listener set on the session too
        events.First().CausationId.ShouldBe("listener-cause");

        var started = await query.Events.FetchStreamAsync(listener.StartNew);
        started.Single().Data.ShouldBeOfType<CEvent>();
    }
}
