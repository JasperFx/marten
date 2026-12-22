using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

public partial class multi_stream_projection_regressions: OneOffConfigurationsContext
{
    public static IEnumerable<object[]> AppendModes() =>
    [
        [EventAppendMode.Rich],
        [EventAppendMode.Quick],
        [EventAppendMode.QuickWithServerTimestamps]
    ];

    // jasperfx#1399: under a Quick append the inline pass runs before Postgres assigns sequences, so every
    // IEvent.Sequence is still 0 there. A grouping that builds an event by hand and copies another event's Sequence
    // copies that 0, and the copy can't be told apart from a brand-new synthetic event: compare
    // a_new_event_added_after_the_save, which wants the opposite placement for an identical-looking event. Only
    // Rich append, which assigns sequences before the inline pass, can honor a hand-copied Sequence.
    public static IEnumerable<object[]> AppendModesThatKnowSequencesInline() =>
    [
        [EventAppendMode.Rich]
    ];

    //////////////////////////////////////////////////////////////////////////
    // Case for interleaved events in batch                                 //
    //////////////////////////////////////////////////////////////////////////
    [Theory(DisplayName = "EventSourcingTests.Bugs.inline_and_async_multi_stream_projections_fold_one_save_in_the_same_order.the_events_of_one_save")]
    [MemberData(nameof(AppendModes))]
    public async Task the_events_of_one_save(EventAppendMode appendMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = appendMode;
            opts.Projections.Add<OneIdentityRulePerEventType>(ProjectionLifecycle.Inline);
        });

        theSession.Events.StartStream(
            Guid.NewGuid(),
            new EventTypeA("a1"),
            new EventTypeB("b1"),
            new EventTypeA("a2"),
            new EventTypeB("b2"),
            new EventTypeA("a3"));
        await theSession.SaveChangesAsync();
        var inline = await theStore.QuerySession().LoadAsync<View>("all");

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<OneIdentityRulePerEventType>(CancellationToken.None);
        var async = await theStore.QuerySession().LoadAsync<View>("all");

        async.Labels.ShouldBe(["a1", "b1", "a2", "b2", "a3"]);
        inline.Labels.ShouldBe(async.Labels);
    }

    public class OneIdentityRulePerEventType : BaseLabelingMultiStreamProjection
    {
        public OneIdentityRulePerEventType()
        {
            Identity<EventTypeA>(_ => "all");
            Identity<EventTypeB>(_ => "all");
        }
    }

    //////////////////////////////////////////////////////////////////////////
    // Case for grouping inserting event in the beginning                   //
    //////////////////////////////////////////////////////////////////////////
    [Theory(DisplayName = "EventSourcingTests.Bugs.inline_and_async_multi_stream_projections_fold_one_save_in_the_same_order.a_new_event_added_before_the_save")]
    [MemberData(nameof(AppendModes))]
    public async Task a_new_event_added_before_the_save(EventAppendMode appendMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = appendMode;
            opts.Projections.Add<NewEventBeforeTheSave>(ProjectionLifecycle.Inline);
        });

        theSession.Events.StartStream(
            Guid.NewGuid(),
            new EventTypeA("a"),
            new EventTypeB("b"));
        await theSession.SaveChangesAsync();
        var inline = await theStore.QuerySession().LoadAsync<View>("all");

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<NewEventBeforeTheSave>(CancellationToken.None);
        var async = await theStore.QuerySession().LoadAsync<View>("all");

        async.Labels.ShouldBe(["c", "a", "b"]);
        inline.Labels.ShouldBe(async.Labels);
    }

    public class NewEventBeforeTheSave : BaseLabelingMultiStreamProjection
    {
        public NewEventBeforeTheSave()
        {
            CustomGrouping((_, events, grouping) =>
            {
                grouping.AddEvent("all", new Event<EventTypeC>(new EventTypeC("c")) { Id = Guid.NewGuid() });
                grouping.AddEvent("all", events[0]);
                grouping.AddEvent("all", events[1]);
                return Task.CompletedTask;
            });
        }
    }

    //////////////////////////////////////////////////////////////////////////
    // Case for grouping adding event at the end of the batch               //
    // c has no sequence, so the daemon sorts: c, a, b                      //
    //////////////////////////////////////////////////////////////////////////
    [Theory(DisplayName = "EventSourcingTests.Bugs.inline_and_async_multi_stream_projections_fold_one_save_in_the_same_order.a_new_event_added_after_the_save")]
    [MemberData(nameof(AppendModes))]
    public async Task a_new_event_added_after_the_save(EventAppendMode appendMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = appendMode;
            opts.Projections.Add<NewEventAfterTheSave>(ProjectionLifecycle.Inline);
        });

        theSession.Events.StartStream(
            Guid.NewGuid(),
            new EventTypeA("a"),
            new EventTypeB("b"));
        await theSession.SaveChangesAsync();
        var inline = await theStore.QuerySession().LoadAsync<View>("all");

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<NewEventAfterTheSave>(CancellationToken.None);
        var async = await theStore.QuerySession().LoadAsync<View>("all");

        async.Labels.ShouldBe(["c", "a", "b"]);
        inline.Labels.ShouldBe(async.Labels);
    }

    public class NewEventAfterTheSave : BaseLabelingMultiStreamProjection
    {
        public NewEventAfterTheSave()
        {
            CustomGrouping((_, events, grouping) =>
            {
                grouping.AddEvent("all", events[0]);
                grouping.AddEvent("all", events[1]);
                grouping.AddEvent("all", new Event<EventTypeC>(new EventTypeC("c")) { Id = Guid.NewGuid() });
                return Task.CompletedTask;
            });
        }
    }

    //////////////////////////////////////////////////////////////////////////
    // Case for grouping adding a copy of the later event                   //
    // c has b's sequence, so the daemon sorts: a, b, c                     //
    //////////////////////////////////////////////////////////////////////////
    [Theory(DisplayName = "EventSourcingTests.Bugs.inline_and_async_multi_stream_projections_fold_one_save_in_the_same_order.an_event_with_the_later_events_sequence")]
    [MemberData(nameof(AppendModesThatKnowSequencesInline))]
    public async Task an_event_with_the_later_events_sequence(EventAppendMode appendMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = appendMode;
            opts.Projections.Add<CopyOfTheLaterEvent>(ProjectionLifecycle.Inline);
        });

        theSession.Events.StartStream(
            Guid.NewGuid(),
            new EventTypeA("a"),
            new EventTypeB("b"));
        await theSession.SaveChangesAsync();
        var inline = await theStore.QuerySession().LoadAsync<View>("all");

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<CopyOfTheLaterEvent>(CancellationToken.None);
        var async = await theStore.QuerySession().LoadAsync<View>("all");

        async.Labels.ShouldBe(["a", "b", "c"]);
        inline.Labels.ShouldBe(async.Labels);
    }

    public class CopyOfTheLaterEvent : BaseLabelingMultiStreamProjection
    {
        public CopyOfTheLaterEvent()
        {
            CustomGrouping((_, events, grouping) =>
            {
                grouping.AddEvent("all", events[1]);
                grouping.AddEvent("all", new Event<EventTypeC>(new EventTypeC("c")) { Id = Guid.NewGuid(), Sequence = events[1].Sequence });
                grouping.AddEvent("all", events[0]);
                return Task.CompletedTask;
            });
        }
    }

    //////////////////////////////////////////////////////////////////////////
    // Case for grouping adding a copy of the earlier event                 //
    //////////////////////////////////////////////////////////////////////////
    [Theory(DisplayName = "EventSourcingTests.Bugs.inline_and_async_multi_stream_projections_fold_one_save_in_the_same_order.an_event_with_the_earlier_events_sequence")]
    [MemberData(nameof(AppendModesThatKnowSequencesInline))]
    public async Task an_event_with_the_earlier_events_sequence(EventAppendMode appendMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = appendMode;
            opts.Projections.Add<CopyOfTheEarlierEvent>(ProjectionLifecycle.Inline);
        });

        theSession.Events.StartStream(
            Guid.NewGuid(),
            new EventTypeA("a"),
            new EventTypeB("b"));
        await theSession.SaveChangesAsync();
        var inline = await theStore.QuerySession().LoadAsync<View>("all");

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<CopyOfTheEarlierEvent>(CancellationToken.None);
        var async = await theStore.QuerySession().LoadAsync<View>("all");

        async.Labels.ShouldBe(["a", "c", "b"]);
        inline.Labels.ShouldBe(async.Labels);
    }

    public class CopyOfTheEarlierEvent : BaseLabelingMultiStreamProjection
    {
        public CopyOfTheEarlierEvent()
        {
            CustomGrouping((_, events, grouping) =>
            {
                grouping.AddEvent("all", events[0]);
                grouping.AddEvent("all", new Event<EventTypeC>(new EventTypeC("c")) { Id = Guid.NewGuid(), Sequence = events[0].Sequence });
                grouping.AddEvent("all", events[1]);
                return Task.CompletedTask;
            });
        }
    }

    //////////////////////////////////////////////////////////////////////////
    // Case for grouping adding an event made with WithData                 //
    //////////////////////////////////////////////////////////////////////////
    [Theory(DisplayName = "EventSourcingTests.Bugs.inline_and_async_multi_stream_projections_fold_one_save_in_the_same_order.an_event_made_with_WithData")]
    [MemberData(nameof(AppendModes))]
    public async Task an_event_made_with_WithData(EventAppendMode appendMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = appendMode;
            opts.Projections.Add<WithDataOfTheEarlierEvent>(ProjectionLifecycle.Inline);
        });

        theSession.Events.StartStream(
            Guid.NewGuid(),
            new EventTypeA("a"),
            new EventTypeB("b"));
        await theSession.SaveChangesAsync();
        var inline = await theStore.QuerySession().LoadAsync<View>("all");

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<WithDataOfTheEarlierEvent>(CancellationToken.None);
        var async = await theStore.QuerySession().LoadAsync<View>("all");

        async.Labels.ShouldBe(["a", "c", "b"]);
        inline.Labels.ShouldBe(async.Labels);
    }

    public class WithDataOfTheEarlierEvent : BaseLabelingMultiStreamProjection
    {
        public WithDataOfTheEarlierEvent()
        {
            CustomGrouping((_, events, grouping) =>
            {
                grouping.AddEvent("all", events[0]);
                grouping.AddEvent("all", events[0].WithData(new EventTypeC("c")));
                grouping.AddEvent("all", events[1]);
                return Task.CompletedTask;
            });
        }
    }

    // Shared types
    public record EventTypeA(string Label);

    public record EventTypeB(string Label);

    public record EventTypeC(string Label);

    public class View
    {
        public string Id { get; set; } = "";
        public List<string> Labels { get; set; } = [];
    }

    public class BaseLabelingMultiStreamProjection : MultiStreamProjection<View, string>
    {
        public void Apply(View view, EventTypeA e) => view.Labels.Add(e.Label);
        public void Apply(View view, EventTypeB e) => view.Labels.Add(e.Label);
        public void Apply(View view, EventTypeC e) => view.Labels.Add(e.Label);
    }
}
