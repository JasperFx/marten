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

public record Bug6331MomentBooked(Bug6331Moment Moment);

public class Bug6331MomentTally
{
    public Bug6331Moment Id { get; set; }
    public int Count { get; set; }
    public void Apply(Bug6331MomentBooked _) => Count++;
}

public partial class Bug6331MomentTallyProjection: MultiStreamProjection<Bug6331MomentTally, Bug6331Moment>
{
    public Bug6331MomentTallyProjection()
    {
        Identity<Bug6331MomentBooked>(x => x.Moment);
    }
}

/// <summary>
/// #6331, found in the Wolverine 7.2 HotelManagement rehearsal. A tag type wrapping a value no tag table can hold
/// registered without complaint, and the store only refused it when it built the tag table at host start. A tag
/// table keeps the tag's inner value in a column of that type, so the registration has to say so. Since #6341 a
/// DateOnly is one of the supported values (a date column), so a DateTime is the unsupported one here.
/// </summary>
public partial class dcb_tag_storage_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6331_unsupported_tag_value_types_are_refused_at_registration.register_tag_type_through_the_options_interface_refuses_a_date_time_tag")]
    public void register_tag_type_through_the_options_interface_refuses_a_date_time_tag()
    {
        IEventStoreOptions events = new StoreOptions().Events;

        var ex = Should.Throw<InvalidOperationException>(() => events.RegisterTagType<Bug6331Moment>());

        ex.Message.ShouldContain("Unsupported tag value type 'DateTime'");
        ex.Message.ShouldContain(nameof(Bug6331Moment));
        ex.Message.ShouldContain("Supported types: String, Guid, Int32, Int64, Int16, DateOnly");
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6331_unsupported_tag_value_types_are_refused_at_registration.register_tag_type_with_a_table_suffix_refuses_a_date_time_tag")]
    public void register_tag_type_with_a_table_suffix_refuses_a_date_time_tag()
    {
        IEventStoreOptions events = new StoreOptions().Events;

        Should.Throw<InvalidOperationException>(() => events.RegisterTagType<Bug6331Moment>("moment"))
            .Message.ShouldContain("Unsupported tag value type 'DateTime'");
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6331_unsupported_tag_value_types_are_refused_at_registration.register_tag_type_accepts_a_date_only_tag")]
    public void register_tag_type_accepts_a_date_only_tag()
    {
        // #6341
        new StoreOptions().EventGraph.RegisterTagType<Bug6331Day>().SimpleType.ShouldBe(typeof(DateOnly));
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6331_unsupported_tag_value_types_are_refused_at_registration.a_refused_registration_leaves_nothing_registered")]
    public void a_refused_registration_leaves_nothing_registered()
    {
        var graph = new StoreOptions().EventGraph;

        Should.Throw<InvalidOperationException>(() => graph.RegisterTagType<Bug6331Moment>());

        graph.FindTagType(typeof(Bug6331Moment)).ShouldBeNull();
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6331_unsupported_tag_value_types_are_refused_at_registration.the_explicit_unwrapper_overload_refuses_an_unsupported_inner_type")]
    public void the_explicit_unwrapper_overload_refuses_an_unsupported_inner_type()
    {
        IEventStoreOptions events = new StoreOptions().Events;

        var ex = Should.Throw<InvalidOperationException>(() =>
            events.RegisterTagType<Bug6331Moment, DateTime>(x => x.Value, "moment"));

        ex.Message.ShouldContain("Unsupported tag value type 'DateTime'");
        new StoreOptions().EventGraph.FindTagType(typeof(Bug6331Moment)).ShouldBeNull();
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6331_unsupported_tag_value_types_are_refused_at_registration.supported_inner_types_still_register")]
    public void supported_inner_types_still_register()
    {
        IEventStoreOptions events = new StoreOptions().Events;

        events.RegisterTagType<Bug6331Week>().SimpleType.ShouldBe(typeof(string));
        events.RegisterTagType<TicketId>().SimpleType.ShouldBe(typeof(Guid));
        events.RegisterTagType<Bug6331Day, DateOnly>(x => x.Value, "day").SimpleType.ShouldBe(typeof(DateOnly));
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6331_unsupported_tag_value_types_are_refused_at_registration.a_registration_made_around_the_store_options_is_refused_when_the_store_is_built")]
    public void a_registration_made_around_the_store_options_is_refused_when_the_store_is_built()
    {
        // EventRegistry's own member, which Marten's checked one hides: the store refuses it when it is built,
        // not later when the tag table is
        var ex = Should.Throw<InvalidOperationException>(() =>
            StoreOptions(opts => ((EventRegistry)opts.EventGraph).RegisterTagType<Bug6331Moment>()));

        ex.Message.ShouldContain("Unsupported tag value type 'DateTime'");
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6331_unsupported_tag_value_types_are_refused_at_registration.discovery_passes_over_an_identity_wrapping_an_unsupported_type_and_says_why")]
    public void discovery_passes_over_an_identity_wrapping_an_unsupported_type_and_says_why()
    {
        // Marten refuses such a projection on its own (its document has no usable id), so the discovery filter is
        // exercised directly: an application must not fail to start over a tag it never asked for (#5649)
        var logger = new RecordingLogger_6331();
        var graph = new StoreOptions().EventGraph;
        var projection = new Bug6331MomentTallyProjection();

        graph.ProjectionsForTagDiscovery([projection], logger).ShouldBeEmpty();

        logger.Warnings.ShouldHaveSingleItem().ShouldContain("Unsupported tag value type 'DateTime'");
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6331_unsupported_tag_value_types_are_refused_at_registration.discovery_keeps_an_identity_it_can_store")]
    public void discovery_keeps_an_identity_it_can_store()
    {
        var logger = new RecordingLogger_6331();
        var graph = new StoreOptions().EventGraph;
        var projection = new TicketSummaryProjection();

        graph.ProjectionsForTagDiscovery([projection], logger).ShouldHaveSingleItem().ShouldBeSameAs(projection);

        logger.Warnings.ShouldBeEmpty();
    }

    private class RecordingLogger_6331: ILogger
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
