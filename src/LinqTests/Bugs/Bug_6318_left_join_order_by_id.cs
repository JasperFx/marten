#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public sealed class Bug6318Item
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public Guid? ParentId { get; set; }
}

public sealed record Bug6318Row(Bug6318Item Item, string? ParentCode);

public sealed record Bug6318ChildRow(string Code, Guid? ChildId);

// #6318: ordering joined rows by a side's Id referenced <cte>.id, a column the side's CTE did not select
public class Bug_6318_left_join_order_by_id: BugIntegrationContext
{
    private Bug6318Item[] _items = null!;
    private IQuerySession _query = null!;

    private async Task Seed()
    {
        var parent = new Bug6318Item { Id = Guid.NewGuid(), Code = "17" };
        _items =
        [
            parent,
            new Bug6318Item { Id = Guid.NewGuid(), Code = "1700", ParentId = parent.Id },
            new Bug6318Item { Id = Guid.NewGuid(), Code = "17", ParentId = parent.Id },
            new Bug6318Item { Id = Guid.NewGuid(), Code = "19" }
        ];

        theSession.Store(_items);
        await theSession.SaveChangesAsync();

        // a query session reads through QueryOnly storage, whose select list leaves out d.id
        _query = theStore.QuerySession();
        Disposables.Add(_query);
    }

    [Fact]
    public async Task order_by_outer_id_after_left_join()
    {
        await Seed();

        var rows = await _query.Query<Bug6318Item>()
            .LeftJoin(_query.Query<Bug6318Item>(), c => c.ParentId, p => (Guid?)p.Id,
                (c, p) => new Bug6318Row(c, p!.Code))
            .OrderBy(r => r.Item.Id)
            .ToListAsync();

        rows.Select(r => r.Item.Id).ShouldBe(_items.Select(x => x.Id).Order());
    }

    [Fact]
    public async Task then_by_outer_id_descending_with_paging_after_left_join()
    {
        await Seed();

        var rows = await _query.Query<Bug6318Item>()
            .LeftJoin(_query.Query<Bug6318Item>(), c => c.ParentId, p => (Guid?)p.Id,
                (c, p) => new Bug6318Row(c, p!.Code))
            .OrderBy(r => r.Item.Code).ThenByDescending(r => r.Item.Id)
            .Skip(1).Take(2)
            .ToListAsync();

        var expected = _items.OrderBy(x => x.Code, StringComparer.Ordinal).ThenByDescending(x => x.Id)
            .Skip(1).Take(2).Select(x => x.Id);
        rows.Select(r => r.Item.Id).ShouldBe(expected);
    }

    [Fact]
    public async Task order_by_inner_id_when_the_inner_key_is_not_id()
    {
        await Seed();

        // the inner side joins on ParentId, so its CTE does not select d.id for the join itself
        var rows = await _query.Query<Bug6318Item>()
            .LeftJoin(_query.Query<Bug6318Item>(), p => (Guid?)p.Id, c => c.ParentId,
                (p, c) => new Bug6318ChildRow(p.Code, c!.Id))
            .OrderBy(r => r.ChildId)
            .ToListAsync();

        rows.Where(r => r.ChildId != null).Select(r => r.ChildId)
            .ShouldBe(_items.Where(x => x.ParentId != null).Select(x => (Guid?)x.Id).Order());
    }
}
