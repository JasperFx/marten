using System;
using System.Threading;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     #6455. <c>SaveChangesAsync</c> prepares the session's events before it calls the before-save listeners, so
///     an event a listener appends to a stream of the save is written unprepared (timestamp <c>-infinity</c>, no
///     metadata), and a stream a listener starts is lost without an error.
/// </summary>
public partial class appending_events_regressions
{
    public class AppendingListener: DocumentSessionListenerBase
    {
        public Guid AppendTo { get; set; }
        public Guid Start { get; set; }

        public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
        {
            session.Events.Append(AppendTo, new BEvent());
            session.Events.StartStream(Start, new CEvent());
            return Task.CompletedTask;
        }
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6455_before_save_listener_appends_events.events_a_before_save_listener_appends_are_saved_whole",
        Skip = "Needs design: #6455")]
    public async Task events_a_before_save_listener_appends_are_saved_whole()
    {
        var listener = new AppendingListener { AppendTo = Guid.NewGuid(), Start = Guid.NewGuid() };
        StoreOptions(opts =>
        {
            opts.Events.MetadataConfig.EnableAll();
            opts.Listeners.Add(listener);
        });

        await using (var session = theStore.LightweightSession())
        {
            session.CorrelationId = "trace-2";
            session.Events.StartStream(listener.AppendTo, new AEvent());
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        var events = await query.Events.FetchStreamAsync(listener.AppendTo);
        events.Count.ShouldBe(2);
        events[1].Timestamp.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));
        events[1].CorrelationId.ShouldBe("trace-2");

        (await query.Events.FetchStreamStateAsync(listener.Start)).ShouldNotBeNull();
    }
}
