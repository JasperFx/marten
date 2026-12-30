#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten;
using Marten.Patching;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace PatchingTests.Patching;

/// <summary>
///     PostgreSQL's <c>array || array</c> joins the two arrays, so an element that is an array itself was spread into
///     the collection it was appended to, and the document could not be read any more.
/// </summary>
public class patching_a_collection_of_collections: OneOffConfigurationsContext
{
    public class Board
    {
        public Guid Id { get; set; }
        public List<int[]>? Rows { get; set; } = new();
        public List<string> Names { get; set; } = new();
    }

    private async Task<Guid> boardWith(params int[][] rows)
    {
        var board = new Board { Id = Guid.NewGuid(), Rows = rows.ToList() };
        await using var session = theStore.LightweightSession();
        session.Store(board);
        await session.SaveChangesAsync();
        return board.Id;
    }

    private async Task patch(Guid id, Action<IPatchExpression<Board>> configure)
    {
        await using var session = theStore.LightweightSession();
        configure(session.Patch<Board>(id));
        await session.SaveChangesAsync();
    }

    private async Task rowsShouldBe(Guid id, params int[][] expected)
    {
        await using var query = theStore.QuerySession();

        // The stored JSON first: a document whose rows were spread fails to load at all
        var json = await query.Json.FindByIdAsync<Board>(id);
        var stored = System.Text.Json.JsonDocument.Parse(json!).RootElement.GetProperty("Rows").GetRawText();
        stored.Replace(" ", "").ShouldBe(System.Text.Json.JsonSerializer.Serialize(expected));

        (await query.LoadAsync<Board>(id))!.Rows!.ShouldBe(expected);
    }

    [Fact]
    public async Task append_to_a_collection_that_is_empty()
    {
        var id = await boardWith();
        await patch(id, x => x.Append(b => b.Rows!, new[] { 1, 2 }));
        await rowsShouldBe(id, [1, 2]);
    }

    [Fact]
    public async Task append_twice()
    {
        var id = await boardWith();
        await patch(id, x => x.Set(b => b.Rows, null));
        await patch(id, x => x.Append(b => b.Rows!, new[] { 1, 2 }).Append(b => b.Rows!, new[] { 3, 4 }));
        await rowsShouldBe(id, [1, 2], [3, 4]);
    }

    [Fact]
    public async Task append_an_empty_array()
    {
        var id = await boardWith([1, 2]);
        await patch(id, x => x.Append(b => b.Rows!, Array.Empty<int>()));
        await rowsShouldBe(id, [1, 2], []);
    }

    [Fact]
    public async Task append_if_not_exists()
    {
        var id = await boardWith([1, 2, 3]);

        // Neither a part of an existing row nor the same numbers in another order is that row
        await patch(id, x => x.AppendIfNotExists(b => b.Rows!, new[] { 1, 2 }));
        await patch(id, x => x.AppendIfNotExists(b => b.Rows!, new[] { 3, 2, 1 }));
        await patch(id, x => x.AppendIfNotExists(b => b.Rows!, new[] { 1, 2, 3 }));

        await rowsShouldBe(id, [1, 2, 3], [1, 2], [3, 2, 1]);
    }

    [Fact]
    public async Task insert_and_insert_if_not_exists()
    {
        var id = await boardWith([5, 6]);
        await patch(id, x => x.Insert(b => b.Rows!, new[] { 1, 2 }, 0));
        await rowsShouldBe(id, [1, 2], [5, 6]);

        await patch(id, x => x.InsertIfNotExists(b => b.Rows!, new[] { 1, 2 }, 0));
        await patch(id, x => x.InsertIfNotExists(b => b.Rows!, new[] { 1 }, 0));
        await rowsShouldBe(id, [1], [1, 2], [5, 6]);
    }

    [Theory]
    [InlineData(RemoveAction.RemoveFirst)]
    [InlineData(RemoveAction.RemoveAll)]
    public async Task remove(RemoveAction action)
    {
        var id = await boardWith([1, 2], [3, 4], [1, 2]);
        await patch(id, x => x.Remove(b => b.Rows!, new[] { 1, 2 }, action));

        if (action == RemoveAction.RemoveFirst)
        {
            await rowsShouldBe(id, [3, 4], [1, 2]);
        }
        else
        {
            await rowsShouldBe(id, [3, 4]);
        }
    }

    [Fact]
    public async Task elements_that_are_not_arrays_are_patched_as_before()
    {
        var id = await boardWith();
        await patch(id, x => x
            .Append(b => b.Names, "a")
            .Append(b => b.Names, "b")
            .AppendIfNotExists(b => b.Names, "a")
            .AppendIfNotExists(b => b.Names, "c")
            .Append(b => b.Names, "b")
            .Remove(b => b.Names, "b", RemoveAction.RemoveAll));

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Board>(id))!.Names.ShouldBe(["a", "c"]);
    }
}
