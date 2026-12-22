#nullable enable
using System;
using System.Threading.Tasks;
using Marten.Patching;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace PatchingTests.Patching;

public class EmptyPatchTarget
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

/// <summary>
/// #6361. <c>Patch&lt;T&gt;(id)</c> / <c>Patch&lt;T&gt;(filter)</c> queues its operation before any action is
/// added. One that never gets an action wrote no SQL into the batch command the page had already started for
/// it, and Npgsql refused the whole save with "CommandText property has not been initialized". An empty patch
/// is a no-op, and the rest of the save goes ahead.
/// </summary>
/// <remarks>
/// The empty patch by id, by filter and beside other work are the shared PatchingCompliance facts (jasperfx#1474);
/// the paging case stays here because it needs Marten's <c>UpdateBatchSize</c>.
/// </remarks>
public class Bug_6361_an_empty_patch_is_a_no_op: BugIntegrationContext
{
    [Fact]
    public async Task empty_patches_spanning_more_than_one_page()
    {
        StoreOptions(opts => opts.UpdateBatchSize = 3);

        var target = new EmptyPatchTarget { Id = Guid.NewGuid(), Name = "original", Count = 1 };
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        var others = new EmptyPatchTarget[4];
        await using (var session = theStore.LightweightSession())
        {
            for (var i = 0; i < others.Length; i++)
            {
                session.Patch<EmptyPatchTarget>(target.Id);
                others[i] = new EmptyPatchTarget { Id = Guid.NewGuid(), Name = "other" + i };
                session.Store(others[i]);
            }

            session.Patch<EmptyPatchTarget>(target.Id).Increment(x => x.Count);
            session.Patch<EmptyPatchTarget>(target.Id);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<EmptyPatchTarget>(target.Id))!.Count.ShouldBe(2);
        foreach (var other in others)
        {
            (await query.LoadAsync<EmptyPatchTarget>(other.Id))!.Name.ShouldBe(other.Name);
        }
    }
}
