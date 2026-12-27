#nullable enable
using System;
using System.Threading.Tasks;
using Marten.Patching;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace PatchingTests.Patching;

/// <summary>
/// #6437. <c>mt_jsonb_move</c> and <c>mt_jsonb_copy</c> read the source with <c>#&gt;</c>, which is SQL NULL when
/// the stored document does not hold the path, and handed that to the strict <c>jsonb_set</c>. The patch then set
/// <c>data</c> to NULL and the whole save failed with 23502. A Rename or Duplicate of a member the document does
/// not hold now leaves the document as it is.
/// </summary>
public partial class patching_regressions
{
    [Fact(DisplayName = "PatchingTests.Patching.Bug_6437_rename_or_duplicate_of_a_missing_member.rename_of_a_member_the_document_does_not_hold")]
    public async Task rename_of_a_member_the_document_does_not_hold()
    {
        var target = Target.Random();
        target.String = "keep";
        var other = Target.Random();
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        await using (var session = theStore.LightweightSession())
        {
            // No stored Target has a "Legacy" member
            session.Patch<Target>(target.Id).Rename("Legacy", x => x.String);
            session.Store(other);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id))!.String.ShouldBe("keep");
        (await query.LoadAsync<Target>(other.Id)).ShouldNotBeNull();
    }

    [Fact(DisplayName = "PatchingTests.Patching.Bug_6437_rename_or_duplicate_of_a_missing_member.duplicate_of_a_member_the_document_does_not_hold")]
    public async Task duplicate_of_a_member_the_document_does_not_hold()
    {
        var target = Target.Random();
        target.Inner = null;
        target.AnotherString = "keep";
        var other = Target.Random();
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        await using (var session = theStore.LightweightSession())
        {
            // Inner is null, so the stored document has no Inner.String
            session.Patch<Target>(target.Id).Duplicate(x => x.Inner!.String, x => x.AnotherString);
            session.Store(other);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id))!.AnotherString.ShouldBe("keep");
        (await query.LoadAsync<Target>(other.Id)).ShouldNotBeNull();
    }
}
