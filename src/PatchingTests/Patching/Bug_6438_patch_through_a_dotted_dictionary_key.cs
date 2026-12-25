#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;
using Marten.Patching;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace PatchingTests.Patching;

/// <summary>
/// #6438. A dictionary key was appended to the patch path as one more dot-separated segment, and
/// mt_jsonb_path_to_array splits the path at every '.', so a key such as "north.east" addressed
/// Scores → north → east and the patch silently changed nothing. A path whose segments hold a '.' now travels to
/// mt_jsonb_patch as an array of segments as well.
/// </summary>
public partial class patching_regressions
{
    private async Task<Target> storeWithDottedKeyAsync()
    {
        var target = Target.Random();
        target.NumberByKey = new Dictionary<string, int> { ["north.east"] = 5, ["south"] = 1 };
        target.LongByKey = new Dictionary<string, long> { ["north.east"] = 5 };
        await using var session = theStore.LightweightSession();
        session.Store(target);
        await session.SaveChangesAsync();
        return target;
    }

    [Fact(DisplayName = "PatchingTests.Patching.Bug_6438_patch_through_a_dotted_dictionary_key.increment_a_dotted_key")]
    public async Task increment_a_dotted_key()
    {
        var target = await storeWithDottedKeyAsync();

        await using (var session = theStore.LightweightSession())
        {
            session.Patch<Target>(target.Id).Increment(x => x.NumberByKey["north.east"]);
            session.Patch<Target>(target.Id).Increment(x => x.LongByKey["north.east"], 10);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        var loaded = (await query.LoadAsync<Target>(target.Id))!;
        loaded.NumberByKey["north.east"].ShouldBe(6);
        loaded.NumberByKey.ShouldNotContainKey("north");
        loaded.LongByKey["north.east"].ShouldBe(15);
    }

    [Fact(DisplayName = "PatchingTests.Patching.Bug_6438_patch_through_a_dotted_dictionary_key.set_and_delete_a_dotted_key")]
    public async Task set_and_delete_a_dotted_key()
    {
        var target = await storeWithDottedKeyAsync();

        await using (var session = theStore.LightweightSession())
        {
            session.Patch<Target>(target.Id).Set(x => x.NumberByKey["north.east"], 42);
            await session.SaveChangesAsync();
        }

        await using (var query = theStore.QuerySession())
        {
            var loaded = (await query.LoadAsync<Target>(target.Id))!;
            loaded.NumberByKey["north.east"].ShouldBe(42);
            loaded.NumberByKey.ShouldNotContainKey("north");
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Patch<Target>(target.Id).Delete(x => x.NumberByKey["north.east"]);
            await session.SaveChangesAsync();
        }

        await using (var query = theStore.QuerySession())
        {
            var loaded = (await query.LoadAsync<Target>(target.Id))!;
            loaded.NumberByKey.ShouldNotContainKey("north.east");
            loaded.NumberByKey["south"].ShouldBe(1);
        }
    }
}
