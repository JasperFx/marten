#nullable enable
using System;
using System.Collections.Concurrent;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public record struct Bug6331Day(DateOnly Value);

public record struct Bug6331Moment(DateTime Value);

public record struct Bug6331Week(string Value);

public record Bug6331DayBooked(Bug6331Day Day);

public class Bug6331DayTally
{
    public Bug6331Day Id { get; set; }
    public int Count { get; set; }
    public void Apply(Bug6331DayBooked _) => Count++;
}

public partial class Bug6331DayTallyProjection: MultiStreamProjection<Bug6331DayTally, Bug6331Day>
{
    public Bug6331DayTallyProjection()
    {
        Identity<Bug6331DayBooked>(x => x.Day);
    }
}

/// <summary>
/// #6331, found in the Wolverine 7.2 HotelManagement rehearsal. A tag type wrapping a <see cref="DateOnly" />
/// registered without complaint, and the store only refused it when it built the tag table at host start. A tag
/// table keeps the tag's inner value in a column of that type, so only string, Guid, int, long and short work, and
/// the registration has to say so.
/// </summary>
public class Bug_6331_unsupported_tag_value_types_are_refused_at_registration: OneOffConfigurationsContext
{
    [Fact]
    public void register_tag_type_through_the_options_interface_refuses_a_date_only_tag()
    {
        IEventStoreOptions events = new StoreOptions().Events;

        var ex = Should.Throw<InvalidOperationException>(() => events.RegisterTagType<Bug6331Day>());

        ex.Message.ShouldContain("Unsupported tag value type 'DateOnly'");
        ex.Message.ShouldContain(nameof(Bug6331Day));
        ex.Message.ShouldContain("Supported types: string, Guid, int, long, short");
    }

    [Fact]
    public void register_tag_type_with_a_table_suffix_refuses_a_date_only_tag()
    {
        IEventStoreOptions events = new StoreOptions().Events;

        Should.Throw<InvalidOperationException>(() => events.RegisterTagType<Bug6331Day>("day"))
            .Message.ShouldContain("Unsupported tag value type 'DateOnly'");
    }

    [Fact]
    public void register_tag_type_refuses_a_date_time_tag()
    {
        Should.Throw<InvalidOperationException>(() => new StoreOptions().EventGraph.RegisterTagType<Bug6331Moment>())
            .Message.ShouldContain("Unsupported tag value type 'DateTime'");
    }

    [Fact]
    public void a_refused_registration_leaves_nothing_registered()
    {
        var graph = new StoreOptions().EventGraph;

        Should.Throw<InvalidOperationException>(() => graph.RegisterTagType<Bug6331Day>());

        graph.FindTagType(typeof(Bug6331Day)).ShouldBeNull();
    }

    [Fact]
    public void the_explicit_unwrapper_overload_refuses_an_unsupported_inner_type()
    {
        IEventStoreOptions events = new StoreOptions().Events;

        var ex = Should.Throw<InvalidOperationException>(() =>
            events.RegisterTagType<Bug6331Day, DateOnly>(x => x.Value, "day"));

        ex.Message.ShouldContain("Unsupported tag value type 'DateOnly'");
        new StoreOptions().EventGraph.FindTagType(typeof(Bug6331Day)).ShouldBeNull();
    }

    [Fact]
    public void supported_inner_types_still_register()
    {
        IEventStoreOptions events = new StoreOptions().Events;

        events.RegisterTagType<Bug6331Week>().SimpleType.ShouldBe(typeof(string));
        events.RegisterTagType<TicketId>().SimpleType.ShouldBe(typeof(Guid));
    }

    [Fact]
    public void a_registration_made_around_the_store_options_is_refused_when_the_store_is_built()
    {
        // EventRegistry's own member, which Marten's checked one hides: the store refuses it when it is built,
        // not later when the tag table is
        var ex = Should.Throw<InvalidOperationException>(() =>
            StoreOptions(opts => ((EventRegistry)opts.EventGraph).RegisterTagType<Bug6331Day>()));

        ex.Message.ShouldContain("Unsupported tag value type 'DateOnly'");
    }

    [Fact]
    public void discovery_passes_over_an_identity_wrapping_an_unsupported_type_and_says_why()
    {
        // Marten refuses such a projection on its own (its document has no usable id), so the discovery filter is
        // exercised directly: an application must not fail to start over a tag it never asked for (#5649)
        var logger = new RecordingLogger();
        var graph = new StoreOptions().EventGraph;
        var projection = new Bug6331DayTallyProjection();

        graph.ProjectionsForTagDiscovery([projection], logger).ShouldBeEmpty();

        logger.Warnings.ShouldHaveSingleItem().ShouldContain("Unsupported tag value type 'DateOnly'");
    }

    [Fact]
    public void discovery_keeps_an_identity_it_can_store()
    {
        var logger = new RecordingLogger();
        var graph = new StoreOptions().EventGraph;
        var projection = new TicketSummaryProjection();

        graph.ProjectionsForTagDiscovery([projection], logger).ShouldHaveSingleItem().ShouldBeSameAs(projection);

        logger.Warnings.ShouldBeEmpty();
    }

    private class RecordingLogger: ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public string[] Warnings => _warnings.ToArray();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                _warnings.Enqueue(formatter(state, exception));
            }
        }

        private class NullScope: IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}
