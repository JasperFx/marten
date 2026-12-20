#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Linq.MatchesSql;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Writing.Identity;

#region sample_date_only_identity
// One document per day, keyed by the day itself
public class DailySales
{
    public DateOnly Id { get; set; }
    public decimal Total { get; set; }
}

// Or a strong-typed identifier around a day
public readonly record struct BookingDay(DateOnly Value);

public class DayRoster
{
    public BookingDay Id { get; set; }
    public List<string> Staff { get; set; } = new();
}
#endregion

/// <summary>
/// #6341. <see cref="DateOnly" /> document ids, raw and wrapped by a strong-typed identifier: a <c>date</c> id column,
/// always assigned. The JasperFx DateOnlyIdDocumentCompliance suite covers load, upsert, delete, a LINQ range and the
/// diagnostics key; these are the Marten-only surfaces.
/// </summary>
public class date_only_ids: OneOffConfigurationsContext
{
    private static readonly DateOnly Monday = new(2026, 12, 21);

    [Fact]
    public async Task load_many_by_day()
    {
        #region sample_load_many_by_date_only_id
        theSession.Store(
            new DailySales { Id = Monday, Total = 10m },
            new DailySales { Id = Monday.AddDays(1), Total = 20m },
            new DailySales { Id = Monday.AddDays(2), Total = 30m });
        await theSession.SaveChangesAsync();

        var days = await theSession.LoadManyAsync<DailySales>(Monday, Monday.AddDays(2), Monday.AddDays(9));
        #endregion

        days.Select(x => x.Total).OrderBy(x => x).ShouldBe([10m, 30m]);

        (await theSession.LoadManyAsync<DailySales>(new List<DateOnly> { Monday.AddDays(1) }))
            .ShouldHaveSingleItem().Total.ShouldBe(20m);
    }

    [Fact]
    public async Task bulk_insert_days()
    {
        var sales = Enumerable.Range(0, 30)
            .Select(i => new DailySales { Id = Monday.AddDays(i), Total = i })
            .ToArray();

        await theStore.BulkInsertAsync(sales);

        await using var query = theStore.QuerySession();
        (await query.Query<DailySales>().Where(x => x.Id >= Monday.AddDays(10)).CountAsync()).ShouldBe(20);
        (await query.LoadAsync<DailySales>(Monday.AddDays(29))).ShouldNotBeNull().Total.ShouldBe(29m);
    }

    [Fact]
    public async Task linq_on_a_day_id()
    {
        theSession.Store(
            new DailySales { Id = Monday, Total = 1m },
            new DailySales { Id = Monday.AddDays(1), Total = 2m },
            new DailySales { Id = Monday.AddDays(7), Total = 3m });
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();

        (await query.Query<DailySales>().Where(x => x.Id == Monday.AddDays(1)).SingleAsync()).Total.ShouldBe(2m);

        var days = new[] { Monday, Monday.AddDays(7) };
        (await query.Query<DailySales>().Where(x => x.Id.IsOneOf(days)).OrderBy(x => x.Id).ToListAsync())
            .Select(x => x.Total).ShouldBe([1m, 3m]);

        (await query.Query<DailySales>().OrderByDescending(x => x.Id).Select(x => x.Id).FirstAsync())
            .ShouldBe(Monday.AddDays(7));
    }

    [Fact]
    public async Task a_strong_typed_day_id_round_trips_and_queries()
    {
        var day = new BookingDay(Monday);
        theSession.Store(new DayRoster { Id = day, Staff = ["Ann"] });
        theSession.Store(new DayRoster { Id = new BookingDay(Monday.AddDays(1)), Staff = ["Bo"] });
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<DayRoster>(day)).ShouldNotBeNull().Staff.ShouldBe(["Ann"]);
        (await query.Query<DayRoster>().Where(x => x.Id == day).SingleAsync()).Staff.ShouldBe(["Ann"]);
        (await query.Query<DayRoster>().CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task batched_load_by_day()
    {
        theSession.Store(new DailySales { Id = Monday, Total = 5m });
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var batch = query.CreateBatchQuery();
        var loaded = batch.Load<DailySales>(Monday);
        await batch.Execute();

        (await loaded).ShouldNotBeNull().Total.ShouldBe(5m);
    }

    [Fact]
    public void a_day_is_never_generated()
    {
        Should.Throw<InvalidOperationException>(() => theSession.Store(new DailySales { Total = 1m }))
            .Message.ShouldContain("default(DateOnly)");
    }

    [Fact]
    public async Task nothing_depends_on_the_session_date_style()
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
        {
            Options = "-c DateStyle=SQL,DMY"
        };
        StoreOptions(opts => opts.Connection(builder.ConnectionString));

        theSession.Store(new DailySales { Id = new DateOnly(2031, 7, 4), Total = 4m });
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<DailySales>(new DateOnly(2031, 7, 4))).ShouldNotBeNull().Total.ShouldBe(4m);
        (await query.LoadManyAsync<DailySales>(new DateOnly(2031, 7, 4))).ShouldHaveSingleItem();
    }
}
