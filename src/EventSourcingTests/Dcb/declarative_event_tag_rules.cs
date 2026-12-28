#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public interface IInvoiceEvent
{
    Guid Invoice { get; }
}

public record InvoiceId(Guid Value);

public record LineId(Guid Value);

public record InvoiceRaised(Guid Invoice, decimal Amount): IInvoiceEvent;

public record LineInvoiced(Guid Invoice, Guid Line): IInvoiceEvent;

public record UnrelatedThingHappened(string Description);

/// <summary>
/// Tag rules derive a tag from the event's own data, wherever the event is built.
/// <para>
/// <see cref="EventTagInference" /> covers neither case here: it matches a property by its <i>type</i>, so
/// an event naming its identifiers as <c>Guid</c> can never be inferred, and it only runs on the
/// <c>IEventBoundary</c> path. These events reach the store through an ordinary append.
/// </para>
/// </summary>
[Collection("OneOffs")]
public class declarative_event_tag_rules: OneOffConfigurationsContext
{
    private void ConfigureStore(Action<StoreOptions>? extra = null)
    {
        StoreOptions(opts =>
        {
            opts.Events.StreamIdentity = StreamIdentity.AsGuid;
            opts.Events.DcbStorageMode = DcbStorageMode.HStore;

            opts.Events.RegisterTagType<InvoiceId>("invoice");
            opts.Events.RegisterTagType<LineId>("line");

            // One rule per tag type. The first is declared on the interface, so it reaches every event that
            // belongs to an invoice without naming them one by one.
            opts.Events.TagWith<IInvoiceEvent>(e => new InvoiceId(e.Invoice));
            opts.Events.TagWith<LineInvoiced>(e => new LineId(e.Line));

            extra?.Invoke(opts);
        });
    }

    // Both modes since #6231: before it, a bulk insert in TagTables mode wrote no tag rows at all
    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task tags_from_a_rule_survive_a_bulk_insert(DcbStorageMode mode)
    {
        ConfigureStore(opts => opts.Events.DcbStorageMode = mode);

        var invoice = Guid.NewGuid();
        var action = StreamAction.Start(theStore.Events, Guid.NewGuid(), new InvoiceRaised(invoice, 3m));

        await theStore.BulkInsertEventsAsync(new List<StreamAction> { action });

        var found = await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(new InvoiceId(invoice)));
        found.Count.ShouldBe(1);
    }

    public record struct InvoiceTermId(Guid Value);

    /// <summary>
    /// marten#6239 (jasperfx#1356): the typed rules, declared on <c>IEventStoreOptions</c>, so no cast to
    /// <c>EventRegistry</c> is needed. They tag exactly like the untyped ones, and they also record the tag type
    /// the rule produces, which is what lets an Event Model report it.
    /// </summary>
    [Fact]
    public async Task a_typed_rule_tags_the_event_and_reports_its_tag_type()
    {
        StoreOptions(opts =>
        {
            opts.Events.StreamIdentity = StreamIdentity.AsGuid;
            opts.Events.DcbStorageMode = DcbStorageMode.HStore;

            opts.Events.RegisterTagType<InvoiceId>("invoice");
            opts.Events.RegisterTagType<LineId>("line");
            opts.Events.RegisterTagType<InvoiceTermId>("invoice_term");

            #region sample_marten_typed_dcb_tag_rules

            // The second type argument is the tag type the rule produces
            opts.Events.TagWith<IInvoiceEvent, InvoiceId>(e => new InvoiceId(e.Invoice));
            opts.Events.TagWith<LineInvoiced, LineId>(e => new LineId(e.Line));

            // A struct tag type works too, and null still leaves the event untagged
            opts.Events.TagWith<InvoiceRaised, InvoiceTermId>(e =>
                e.Amount == 0m ? null : new InvoiceTermId(e.Invoice));

            #endregion
        });

        var free = Guid.NewGuid();
        var paid = Guid.NewGuid();
        var line = Guid.NewGuid();

        theSession.Events.StartStream(Guid.NewGuid(), new InvoiceRaised(free, 0m));
        theSession.Events.StartStream(Guid.NewGuid(), new InvoiceRaised(paid, 7m));
        theSession.Events.StartStream(Guid.NewGuid(), new LineInvoiced(paid, line));
        theSession.Events.StartStream(Guid.NewGuid(), new UnrelatedThingHappened("no tags here"));
        await theSession.SaveChangesAsync();

        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(new InvoiceId(paid))))
            .Count.ShouldBe(2);

        var byLine = await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(new LineId(line)));
        byLine.Count.ShouldBe(1);
        byLine[0].Data.ShouldBeOfType<LineInvoiced>().Line.ShouldBe(line);

        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(new InvoiceTermId(paid))))
            .Count.ShouldBe(1);
        (await theSession.Events.QueryByTagsAsync(new EventTagQuery().Or(new InvoiceTermId(free))))
            .Count.ShouldBe(0);

        // The registry reports the tag types the typed rules add, counting the rule on the interface
        theStore.Events.TagTypesFromRules(typeof(InvoiceRaised))
            .ShouldBe(new[] { typeof(InvoiceId), typeof(InvoiceTermId) });
        theStore.Events.TagTypesFromRules(typeof(LineInvoiced))
            .ShouldBe(new[] { typeof(InvoiceId), typeof(LineId) });
        theStore.Events.TagTypesFromRules(typeof(UnrelatedThingHappened)).ShouldBeEmpty();
    }

    [Fact]
    public void an_untyped_rule_does_not_report_a_tag_type()
    {
        var options = new StoreOptions();
        options.Events.TagWith<LineInvoiced>(e => new LineId(e.Line));
        options.Events.TagWith<LineInvoiced, InvoiceId>(e => new InvoiceId(e.Invoice));

        options.EventGraph.TagTypesFromRules(typeof(LineInvoiced)).ShouldBe(new[] { typeof(InvoiceId) });
    }

    // marten#6412: stays. It requires the throw at StartStream and a message naming RegisterTagType<InvoiceId>(), which DcbTagRuleCompliance does not
    [Fact]
    public async Task a_rule_producing_an_unregistered_tag_type_says_so()
    {
        ConfigureStore(opts => opts.Events.TagWith<UnrelatedThingHappened>(e => new LineId(Guid.NewGuid())));
        // LineId *is* registered above, so use a type that is not.
        var options = new StoreOptions();
        options.Connection(ConnectionSource.ConnectionString);
        options.Events.DcbStorageMode = DcbStorageMode.HStore;
        options.Events.TagWith<UnrelatedThingHappened>(_ => new InvoiceId(Guid.NewGuid()));

        await using var store = new DocumentStore(options);
        await using var session = store.LightweightSession();

        var ex = Should.Throw<InvalidOperationException>(() =>
            session.Events.StartStream(Guid.NewGuid(), new UnrelatedThingHappened("boom")));

        ex.Message.ShouldContain("not a registered tag type");
        ex.Message.ShouldContain("RegisterTagType<InvoiceId>()");
    }
}
