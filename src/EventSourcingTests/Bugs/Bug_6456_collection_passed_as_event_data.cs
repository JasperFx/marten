using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     #6456: a collection passed among the events of <c>Append</c> or <c>StartStream</c> (an event followed by
///     "the rest" as a list binds to <c>params object[]</c>) was stored as one event of type <c>List&lt;object&gt;</c>.
///     Marten now logs a warning by default, and refuses it with
///     <see cref="IEventStoreOptions.RefuseCollectionsAsEventData" />.
/// </summary>
public class Bug_6456_collection_passed_as_event_data: OneOffConfigurationsContext
{
    [Fact]
    public async Task a_collection_is_stored_with_a_warning_by_default()
    {
        var logger = new RecordingLogger6456();
        StoreOptions(opts => opts.Logger(new DefaultMartenLogger(logger)));

        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(id, new AEvent(), new List<object> { new BEvent() });
            await session.SaveChangesAsync();
        }

        // no break for existing applications: still stored as it was
        await using var query = theStore.QuerySession();
        (await query.Events.FetchStreamAsync(id)).Count.ShouldBe(2);

        logger.Warnings.ShouldContain(x => x.Contains("List<object>") && x.Contains(nameof(IEventStoreOptions.RefuseCollectionsAsEventData)));
    }

    [Fact]
    public void a_collection_is_refused_when_opted_in()
    {
        StoreOptions(opts => opts.Events.RefuseCollectionsAsEventData = true);

        using var session = theStore.LightweightSession();

        var ex = Should.Throw<ArgumentException>(() =>
            session.Events.Append(Guid.NewGuid(), new AEvent(), new List<object> { new BEvent() }));
        ex.Message.ShouldContain("List<object>");

        Should.Throw<ArgumentException>(() =>
            session.Events.StartStream(Guid.NewGuid(), new AEvent(), new[] { new BEvent() }));

        Should.Throw<ArgumentException>(() =>
            session.Events.Append(Guid.NewGuid(), new Dictionary<string, object> { ["a"] = 1 }));
    }

    [Fact]
    public async Task an_event_type_registered_on_purpose_is_still_allowed_when_opted_in()
    {
        StoreOptions(opts =>
        {
            opts.Events.RefuseCollectionsAsEventData = true;
            opts.Events.AddEventType<Bug6456Batch>();
        });

        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            // As an array of one event: on its own, the batch would bind to the IEnumerable<object> overload, which
            // takes its strings as the events
            session.Events.StartStream(id, new object[] { new Bug6456Batch { "one", "two" } });
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.Events.FetchStreamAsync(id)).Single().Data.ShouldBeOfType<Bug6456Batch>();
    }

    private class RecordingLogger6456: ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public string[] Warnings => _warnings.ToArray();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                _warnings.Enqueue(formatter(state, exception));
            }
        }
    }
}

public class Bug6456Batch: List<string>;
