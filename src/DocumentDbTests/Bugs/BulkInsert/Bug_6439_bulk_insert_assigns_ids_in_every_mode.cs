using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Weasel.Core;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

/// <summary>
/// #6439. Only the InsertsOnly path (BulkLoader.LoadAsync) assigned an unassigned id. The temporary-table modes
/// (LoadIntoTempTableAsync) wrote Guid.Empty / 0, so every document after the first was a duplicate of it and was
/// silently ignored or overwrote the earlier one.
/// </summary>
public partial class bulk_insert_regressions
{
    [Theory(DisplayName = "DocumentDbTests.Bugs.Bug_6439_bulk_insert_assigns_ids_in_every_mode.unassigned_guid_ids_are_assigned")]
    [InlineData(BulkInsertMode.InsertsOnly)]
    [InlineData(BulkInsertMode.IgnoreDuplicates)]
    [InlineData(BulkInsertMode.OverwriteExisting)]
    [InlineData(BulkInsertMode.OverwriteIfVersionMatches)]
    public async Task unassigned_guid_ids_are_assigned(BulkInsertMode mode)
    {
        StoreOptions(_ => { });
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Target));

        var docs = Enumerable.Range(0, 3).Select(_ =>
        {
            var target = Target.Random();
            target.Id = Guid.Empty;
            return target;
        }).ToArray();

        await theStore.BulkInsertAsync(docs, mode);

        docs.Select(x => x.Id).ShouldAllBe(id => id != Guid.Empty);
        docs.Select(x => x.Id).Distinct().Count().ShouldBe(3);

        await using var query = theStore.QuerySession();
        (await query.Query<Target>().CountAsync()).ShouldBe(3);
        foreach (var doc in docs)
        {
            (await query.LoadAsync<Target>(doc.Id)).ShouldNotBeNull();
        }
    }

    [Theory(DisplayName = "DocumentDbTests.Bugs.Bug_6439_bulk_insert_assigns_ids_in_every_mode.unassigned_hilo_ids_are_assigned")]
    [InlineData(BulkInsertMode.InsertsOnly)]
    [InlineData(BulkInsertMode.IgnoreDuplicates)]
    [InlineData(BulkInsertMode.OverwriteExisting)]
    [InlineData(BulkInsertMode.OverwriteIfVersionMatches)]
    public async Task unassigned_hilo_ids_are_assigned(BulkInsertMode mode)
    {
        StoreOptions(_ => { });
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(IntDoc));

        var docs = Enumerable.Range(0, 3).Select(_ => new IntDoc()).ToArray();

        await theStore.BulkInsertAsync(docs, mode);

        docs.Select(x => x.Id).ShouldAllBe(id => id > 0);
        docs.Select(x => x.Id).Distinct().Count().ShouldBe(3);

        await using var query = theStore.QuerySession();
        (await query.Query<IntDoc>().CountAsync()).ShouldBe(3);
    }
}
