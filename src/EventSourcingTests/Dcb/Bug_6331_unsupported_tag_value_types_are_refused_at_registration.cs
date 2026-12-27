#nullable enable
using System;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public record struct Bug6331Day(DateOnly Value);

public record struct Bug6331Moment(DateTime Value);

public record struct Bug6331Week(string Value);

/// <summary>
/// #6331, found in the Wolverine 7.2 HotelManagement rehearsal. A tag type wrapping a value no tag table can hold
/// registered without complaint, and the store only refused it when it built the tag table at host start. A tag
/// table keeps the tag's inner value in a column of that type, so the registration has to say so. Since #6341 a
/// DateOnly is one of the supported values (a date column), so a DateTime is the unsupported one here.
/// </summary>
/// <remarks>
/// Since jasperfx#1526 the check is EventRegistry's, and DcbTagLifecycleCompliance holds it to each RegisterTagType
/// overload (nothing left registered), every supported inner type, a store that never finishes building, and tag type
/// discovery passing over an identity it can't store. What stays here is Marten's own copy through
/// <see cref="IEventStoreOptions" />, and Marten's wording.
/// </remarks>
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
}
