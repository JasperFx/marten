using System;
using System.Threading.Tasks;
using Marten;
using Marten.Metadata;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace DocumentDbTests.Bugs;

/// <summary>
/// #6440. Every bulk-written row of a revisioned type got revision 1, so a bulk overwrite of a row stored at
/// revision 3 put it back to 1, and a client holding revision 3 could later pass an optimistic check against
/// content it never saw. An overwrite now takes the stored revision plus one, as a Store does; a new row is 1.
/// </summary>
public partial class bulk_insert_regressions
{
    [Theory(DisplayName = "DocumentDbTests.Bugs.Bug_6440_bulk_overwrite_keeps_counting_revisions.bulk_overwrite_increments_the_stored_revision")]
    [InlineData(BulkInsertMode.OverwriteExisting)]
    [InlineData(BulkInsertMode.OverwriteIfVersionMatches)]
    public async Task bulk_overwrite_increments_the_stored_revision(BulkInsertMode mode)
    {
        StoreOptions(_ => { });
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Bug6440Doc));

        var id = Guid.NewGuid();
        for (var i = 0; i < 3; i++)
        {
            await using var session = theStore.LightweightSession();
            session.Store(new Bug6440Doc { Id = id, Name = "store " + i });
            await session.SaveChangesAsync();
        }

        await using (var query = theStore.QuerySession())
        {
            (await query.LoadAsync<Bug6440Doc>(id))!.Version.ShouldBe(3);
        }

        var fresh = new Bug6440Doc { Id = Guid.NewGuid(), Name = "new" };
        await theStore.BulkInsertAsync([new Bug6440Doc { Id = id, Name = "bulk", Version = 3 }, fresh], mode);

        await using (var query = theStore.QuerySession())
        {
            var overwritten = await query.LoadAsync<Bug6440Doc>(id);
            overwritten!.Name.ShouldBe("bulk");
            overwritten.Version.ShouldBe(4);

            (await query.LoadAsync<Bug6440Doc>(fresh.Id))!.Version.ShouldBe(1);
        }
    }
}

public class Bug6440Doc: IRevisioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Version { get; set; }
}
