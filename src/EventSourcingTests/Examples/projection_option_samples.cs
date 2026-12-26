#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Events.Projections.Flattened;
using Marten.Linq.SoftDeletes;
using Marten.Metadata;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Examples;

public record ParcelLine(string WarehouseId, int Quantity);

public record ParcelShipped(List<ParcelLine> Lines);

public class WarehouseShipments
{
    public string Id { get; set; } = null!;
    public int Quantity { get; set; }
}

#region sample_fan_out_before_grouping

public class WarehouseShipmentsProjection: MultiStreamProjection<WarehouseShipments, string>
{
    public WarehouseShipmentsProjection()
    {
        // Split each ParcelShipped event into its lines first. The lines are combined
        // so that there is only one for each warehouse...
        FanOut<ParcelShipped, ParcelLine>(
            x => x.Lines
                .GroupBy(line => line.WarehouseId)
                .Select(g => new ParcelLine(g.Key, g.Sum(line => line.Quantity))),
            FanoutMode.BeforeGrouping);

        // ...so that every line can go to a different document
        Identity<ParcelLine>(x => x.WarehouseId);
    }

    public void Apply(WarehouseShipments view, ParcelLine line) => view.Quantity += line.Quantity;
}

#endregion

public class StockTable: FlatTableProjection
{
    public StockTable(): base("stock_levels", SchemaNameSource.DocumentSchema)
    {
        Table.AddColumn<Guid>("id").AsPrimaryKey();

        #region sample_flat_table_decrement

        Project<CrateLoaded>(map =>
        {
            map.Increment(x => x.Tonnes);
            map.Increment("crates");
        });

        Project<CrateRemoved>(map =>
        {
            // Subtract a value from the event
            map.Decrement(x => x.Tonnes);

            // Subtract 1
            map.Decrement("crates");
        });

        #endregion
    }
}

public record CrateRemoved(int Tonnes);

public record Act(ActionType Action, string Note);

public class ActedOn: ISoftDeleted
{
    public Guid Id { get; set; }
    public string? Note { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public class ActedOnProjection: SingleStreamProjection<ActedOn, Guid>
{
    public override (ActedOn?, ActionType) DetermineAction(ActedOn? snapshot, Guid identity,
        IReadOnlyList<IEvent> events)
    {
        var act = (Act)events[^1].Data;
        snapshot ??= new ActedOn { Id = identity };
        snapshot.Note = act.Note;
        return (snapshot, act.Action);
    }
}

public class projection_option_samples: OneOffConfigurationsContext
{
    [Fact]
    public async Task fan_out_before_grouping()
    {
        StoreOptions(opts => opts.Projections.Add(new WarehouseShipmentsProjection(), ProjectionLifecycle.Inline));

        theSession.Events.StartStream(new ParcelShipped([new("north", 2), new("south", 3), new("north", 4)]));
        await theSession.SaveChangesAsync();

        (await theSession.LoadAsync<WarehouseShipments>("north"))!.Quantity.ShouldBe(6);
        (await theSession.LoadAsync<WarehouseShipments>("south"))!.Quantity.ShouldBe(3);
    }

    [Fact]
    public async Task decrement_flat_table_columns()
    {
        StoreOptions(opts => opts.Projections.Add(new StockTable(), ProjectionLifecycle.Inline));
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var existing = theSession.Events.StartStream(new CrateLoaded("Coal", 10), new CrateLoaded("Ore", 5),
            new CrateRemoved(4)).Id;
        await theSession.SaveChangesAsync();

        (await read(existing)).ShouldBe((11, 1));
    }

    private async Task<(int, int)> read(Guid id)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var reader = await conn
            .CreateCommand($"select tonnes, crates from {theStore.Options.DatabaseSchemaName}.stock_levels where id = '{id}'")
            .ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    [Theory]
    // starting state, action, row exists, soft deleted, note
    [InlineData(false, ActionType.Store, true, false, "second")]
    [InlineData(false, ActionType.Nothing, true, false, "first")]
    [InlineData(false, ActionType.Delete, true, true, "first")]
    [InlineData(false, ActionType.HardDelete, false, false, null)]
    [InlineData(false, ActionType.StoreThenSoftDelete, true, true, "second")]
    [InlineData(true, ActionType.UnDeleteAndStore, true, false, "second")]
    public async Task what_each_action_type_does(bool startDeleted, ActionType action, bool exists, bool deleted,
        string? note)
    {
        StoreOptions(opts => opts.Projections.Add(new ActedOnProjection(), ProjectionLifecycle.Inline));

        var id = theSession.Events.StartStream(new Act(ActionType.Store, "first")).Id;
        await theSession.SaveChangesAsync();

        if (startDeleted)
        {
            theSession.Events.Append(id, new Act(ActionType.StoreThenSoftDelete, "deleted"));
            await theSession.SaveChangesAsync();
        }

        theSession.Events.Append(id, new Act(action, "second"));
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var doc = await query.Query<ActedOn>().Where(x => x.MaybeDeleted() && x.Id == id).SingleOrDefaultAsync();

        (doc != null).ShouldBe(exists);
        if (doc != null)
        {
            doc.Deleted.ShouldBe(deleted);
            doc.Note.ShouldBe(note);
        }
    }
}
