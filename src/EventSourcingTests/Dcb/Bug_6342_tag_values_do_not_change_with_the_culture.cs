#nullable enable
using System;
using System.Globalization;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public partial class dcb_tag_storage_regressions: OneOffConfigurationsContext
{
    private static readonly IntTagId theIntTag = new(-42);
    private static readonly LongTagId theLongTag = new(-42_000_000_000L);
    private static readonly ShortTagId theShortTag = new(-42);

    /// <summary>
    /// A culture nothing ships with, so these tests do not depend on which cultures the machine has.
    /// It writes a negative number the way <c>fa-IR</c> or <c>sv-SE</c> do under ICU: with a sign that
    /// PostgreSQL cannot cast and that the invariant form never contains.
    /// </summary>
    private static CultureInfo HostileCulture()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~";
        return culture;
    }

    private void storeWith(DcbStorageMode storageMode, EventAppendMode appendMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AddEventType<OrderEventForTagPermutations>();
            opts.Events.DcbStorageMode = storageMode;
            opts.Events.AppendMode = appendMode;

            opts.Events.RegisterTagType<IntTagId>("int_tag");
            opts.Events.RegisterTagType<LongTagId>("long_tag");
            opts.Events.RegisterTagType<ShortTagId>("short_tag");
        });
    }

    private async Task appendTaggedEventUnder(CultureInfo culture)
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = culture;

        try
        {
            var e = theSession.Events.BuildEvent(new OrderEventForTagPermutations("e1"));
            e.WithTag(theIntTag, theLongTag, theShortTag);
            theSession.Events.Append(Guid.NewGuid(), e);
            await theSession.SaveChangesAsync();
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    private async Task assertEveryTagFindsTheEventUnder(CultureInfo culture)
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = culture;

        try
        {
            await using var query = theStore.QuerySession();

            (await query.Events.QueryByTagsAsync(new EventTagQuery().Or<IntTagId>(theIntTag))).Count.ShouldBe(1);
            (await query.Events.QueryByTagsAsync(new EventTagQuery().Or<LongTagId>(theLongTag))).Count.ShouldBe(1);
            (await query.Events.QueryByTagsAsync(new EventTagQuery().Or<ShortTagId>(theShortTag))).Count.ShouldBe(1);

            (await query.Events.EventsExistAsync(new EventTagQuery().Or<IntTagId>(theIntTag))).ShouldBeTrue();
            (await query.Events.EventsExistAsync(new EventTagQuery().Or<LongTagId>(theLongTag))).ShouldBeTrue();
            (await query.Events.EventsExistAsync(new EventTagQuery().Or<ShortTagId>(theShortTag))).ShouldBeTrue();
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // marten#6412: these stay. They cover negative int, long and short tags under a culture whose NegativeSign is "~";
    // DcbDateOnlyTagCompliance covers DateOnly tags only
    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6342_tag_values_do_not_change_with_the_culture.the_hostile_culture_changes_a_plain_to_string")]
    public void the_hostile_culture_changes_a_plain_to_string()
    {
        // The check on the arrangement: without this, the tests below could pass because the culture had
        // no effect.
        (-42).ToString(HostileCulture()).ShouldBe("~42");
    }

    [Theory(DisplayName = "EventSourcingTests.Dcb.Bug_6342_tag_values_do_not_change_with_the_culture.tags_written_under_another_culture_are_found_under_the_invariant_culture")]
    [InlineData(DcbStorageMode.TagTables, EventAppendMode.Quick)]
    [InlineData(DcbStorageMode.HStore, EventAppendMode.Quick)]
    [InlineData(DcbStorageMode.HStore, EventAppendMode.Rich)]
    public async Task tags_written_under_another_culture_are_found_under_the_invariant_culture(
        DcbStorageMode storageMode, EventAppendMode appendMode)
    {
        storeWith(storageMode, appendMode);

        await appendTaggedEventUnder(HostileCulture());

        await assertEveryTagFindsTheEventUnder(CultureInfo.InvariantCulture);
    }

    [Theory(DisplayName = "EventSourcingTests.Dcb.Bug_6342_tag_values_do_not_change_with_the_culture.tags_written_under_the_invariant_culture_are_found_under_another_culture")]
    [InlineData(DcbStorageMode.TagTables, EventAppendMode.Quick)]
    [InlineData(DcbStorageMode.HStore, EventAppendMode.Quick)]
    [InlineData(DcbStorageMode.HStore, EventAppendMode.Rich)]
    public async Task tags_written_under_the_invariant_culture_are_found_under_another_culture(
        DcbStorageMode storageMode, EventAppendMode appendMode)
    {
        storeWith(storageMode, appendMode);

        await appendTaggedEventUnder(CultureInfo.InvariantCulture);

        await assertEveryTagFindsTheEventUnder(HostileCulture());
    }
}
