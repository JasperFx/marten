using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace DocumentDbTests.Bugs;

/// <summary>
/// #6446. A duplicated DateTimeOffset member is a timestamptz column, and Npgsql accepts only offset 0 for that
/// type, so a document whose member had any other offset (DateTimeOffset.Now outside UTC) could not be stored.
/// The column keeps the instant and not the offset, so the binder writes the value in UTC.
/// </summary>
public partial class duplicated_field_regressions
{
    private static readonly DateTimeOffset PlusTwo = new(2026, 12, 25, 10, 30, 0, TimeSpan.FromHours(2));

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6446_duplicated_datetimeoffset_with_an_offset.store_insert_and_update_with_a_non_zero_offset")]
    public async Task store_insert_and_update_with_a_non_zero_offset()
    {
        StoreOptions(opts => opts.Schema.For<Target>()
            .Duplicate(x => x.DateOffset)
            .Duplicate(x => x.NullableDateOffset));
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Target));

        var stored = Target.Random();
        stored.DateOffset = PlusTwo;
        stored.NullableDateOffset = PlusTwo;

        var inserted = Target.Random();
        inserted.DateOffset = PlusTwo;

        await using (var session = theStore.LightweightSession())
        {
            session.Store(stored);
            session.Insert(inserted);
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            inserted.DateOffset = PlusTwo.AddHours(1);
            session.Update(inserted);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.Query<Target>().Where(x => x.DateOffset == PlusTwo).Select(x => x.Id).ToListAsync())
            .ShouldBe([stored.Id]);
        (await query.Query<Target>().Where(x => x.NullableDateOffset == PlusTwo).Select(x => x.Id).ToListAsync())
            .ShouldBe([stored.Id]);
        (await query.Query<Target>().Where(x => x.DateOffset == PlusTwo.AddHours(1)).Select(x => x.Id).ToListAsync())
            .ShouldBe([inserted.Id]);
    }

    [Theory(DisplayName = "DocumentDbTests.Bugs.Bug_6446_duplicated_datetimeoffset_with_an_offset.bulk_insert_with_a_non_zero_offset")]
    [InlineData(BulkInsertMode.InsertsOnly)]
    [InlineData(BulkInsertMode.OverwriteExisting)]
    public async Task bulk_insert_with_a_non_zero_offset(BulkInsertMode mode)
    {
        StoreOptions(opts => opts.Schema.For<Target>()
            .Duplicate(x => x.DateOffset)
            .Duplicate(x => x.NullableDateOffset));
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Target));

        var target = Target.Random();
        target.DateOffset = PlusTwo;
        target.NullableDateOffset = PlusTwo;

        await theStore.BulkInsertAsync([target], mode);

        await using var query = theStore.QuerySession();
        (await query.Query<Target>().Where(x => x.DateOffset == PlusTwo && x.NullableDateOffset == PlusTwo)
            .Select(x => x.Id).ToListAsync()).ShouldBe([target.Id]);
    }
}
