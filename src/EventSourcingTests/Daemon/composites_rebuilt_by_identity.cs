using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Daemon;

public record StageOrderPlaced(string Product);

public class StageOrder
{
    public Guid Id { get; set; }
    public string Product { get; set; } = "";
}

public partial class StageOrderProjection: SingleStreamProjection<StageOrder, Guid>
{
    public void Apply(StageOrderPlaced e, StageOrder order) => order.Product = e.Product;
}

public class StageOrderLine
{
    public Guid Id { get; set; }
    public string Description { get; set; } = "";
}

/// <summary>Is given a session, so it has to say what it reads.</summary>
public partial class StageOrderLineProjection: MultiStreamProjection<StageOrderLine, Guid>
{
    public StageOrderLineProjection() => Identity<Updated<StageOrder>>(x => x.Entity.Id);

    public override Task EnrichEventsAsync(SliceGroup<StageOrderLine, Guid> group, IQuerySession querySession,
        CancellationToken cancellation) => Task.CompletedTask;

    public void Apply(Updated<StageOrder> e, StageOrderLine line) => line.Description = e.Entity.Product;
}

public record StageBasketFilled(System.Collections.Generic.List<string> Lines);

public record StageBasketLineAdded(string Line);

public record StageBasketDropped;

public record StageBasketPaid(Guid Basket, int Amount);

public class StageBasket
{
    public Guid Id { get; set; }
    public System.Collections.Generic.List<string> Lines { get; set; } = new();
}

/// <summary>Takes over the list of an event and adds to it, so folding an event twice shows.</summary>
public partial class StageBasketProjection: SingleStreamProjection<StageBasket, Guid>
{
    public StageBasketProjection() => DeleteEvent<StageBasketDropped>();

    public void Apply(StageBasketFilled e, StageBasket basket) => basket.Lines = e.Lines;
    public void Apply(StageBasketLineAdded e, StageBasket basket) => basket.Lines.Add(e.Line);
}

public class StageBasketAccount
{
    public Guid Id { get; set; }
    public int Paid { get; set; }
}

public partial class StageBasketAccountProjection: MultiStreamProjection<StageBasketAccount, Guid>
{
    public StageBasketAccountProjection()
    {
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Identity<StageBasketPaid>(x => x.Basket);
        Identity<ProjectionDeleted<StageBasket, Guid>>(x => x.Identity);
        DeleteEvent<ProjectionDeleted<StageBasket, Guid>>();
    }

    public void Apply(StageBasketPaid e, StageBasketAccount account) => account.Paid += e.Amount;
}

/// <summary>
/// jasperfx#1573: the two tables that a rebuild of a composite by identity needs. The rebuild itself is covered by
/// <c>CompositeRebuildByIdentityCompliance</c>.
/// </summary>
public class composites_rebuilt_by_identity: IAsyncLifetime
{
    private const string Schema = "composites_by_identity";
    private static readonly string[] Tables = ["mt_rebuild_input", "mt_rebuild_output"];

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Cancellation);
        await conn.DropSchemaAsync(Schema, Cancellation);
    }

    public ValueTask DisposeAsync() => default;

    private static void configure(StoreOptions opts, bool byIdentity)
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = Schema;

        #region sample_declaring_reads_of_a_composite_member

        opts.Projections.CompositeProjectionFor("Orders", composite =>
        {
            composite.Add<StageOrderProjection>();

            // Where the projection is registered, so its class stays as it is
            composite.Add<StageOrderLineProjection>(o =>
            {
                o.ReadsDocumentsOf<StageOrder>();
                o.UpstreamStateIsEnough = true;
            }, stageNumber: 2);

            composite.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        });

        #endregion

        if (!byIdentity) opts.Projections.All.OfType<CompositeProjection>().Single().Options.RebuildStrategy = null;
    }

    private static async Task<string[]> tablesAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Cancellation);
        await using var command = conn.CreateCommand();
        command.CommandText =
            $"select table_name from information_schema.tables where table_schema = '{Schema}' and table_name in ('mt_rebuild_input', 'mt_rebuild_output') order by table_name";
        await using var reader = await command.ExecuteReaderAsync(Cancellation);
        var names = new System.Collections.Generic.List<string>();
        while (await reader.ReadAsync(Cancellation)) names.Add(reader.GetString(0));
        return names.ToArray();
    }

    private static Task<int> runAsync(params string[] command)
        => Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddMarten(opts => configure(opts, true)))
            .RunJasperFxCommands(command);

    [Fact]
    public async Task the_first_such_composite_brings_its_tables_like_any_other_schema_change()
    {
        // A store with the composite, and no strategy
        await using (var before = DocumentStore.For(opts => configure(opts, false)))
        {
            await before.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            (await tablesAsync()).ShouldBeEmpty();
        }

        // Now it is rebuilt by identity. The commands of a deployment see what is missing...
        (await runAsync("db-assert")).ShouldNotBe(0);

        var file = Path.Combine(Path.GetTempPath(), $"{Schema}_{Guid.NewGuid():N}.sql");
        try
        {
            (await runAsync("db-patch", file)).ShouldBe(0);
            var patch = await File.ReadAllTextAsync(file, Cancellation);
            foreach (var table in Tables) patch.ShouldContain($"{Schema}.{table}");
        }
        finally
        {
            File.Delete(file);
            File.Delete(Path.ChangeExtension(file, ".drop.sql"));
        }

        (await tablesAsync()).ShouldBeEmpty();

        // ... and apply it
        (await runAsync("db-apply")).ShouldBe(0);
        (await tablesAsync()).ShouldBe(Tables);
        (await runAsync("db-assert")).ShouldBe(0);
    }

    [Fact]
    public async Task without_a_deployment_step_they_are_created_on_first_use()
    {
        await using (var before = DocumentStore.For(opts => configure(opts, false)))
        {
            await before.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        }

        await using var store = DocumentStore.For(opts => configure(opts, true));
        await store.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent), Cancellation);

        (await tablesAsync()).ShouldBe(Tables);
    }

    [Fact]
    public void the_options_of_a_registration_are_the_members_own()
    {
        using var store = DocumentStore.For(opts => configure(opts, true));

        var composite = store.Options.Projections.All.OfType<CompositeProjection>().Single();
        var member = composite.AllProjections().Single(x => x.ImplementationType == typeof(StageOrderLineProjection));
        member.Options.DocumentsRead.ShouldBe([typeof(StageOrder)]);
        member.Options.UpstreamStateIsEnough.ShouldBeTrue();

        var decision = RebuildStrategyDecision.For(composite.Options, composite, store);
        decision.Effective.ShouldBe(RebuildStrategy.ByIdentity, decision.Reason);
    }

    [Fact]
    public async Task a_document_that_is_deleted_and_created_again_is_folded_once()
    {
        await using var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = Schema;
            opts.Projections.CompositeProjectionFor("Baskets", composite =>
            {
                composite.Add<StageBasketProjection>();
                composite.Add<StageBasketAccountProjection>(stageNumber: 2);
                composite.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
            });
        });

        var basket = Guid.NewGuid();
        object[] history =
        [
            new StageBasketFilled(["a"]), new StageBasketLineAdded("b"), new StageBasketPaid(basket, 10),
            new StageBasketDropped(), new StageBasketPaid(basket, 5), new StageBasketFilled(["c"]),
            new StageBasketLineAdded("d"), new StageBasketPaid(basket, 2)
        ];

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        foreach (var e in history)
        {
            await using var session = store.LightweightSession();
            session.Events.Append(e is StageBasketPaid ? Guid.NewGuid() : basket, e);
            await session.SaveChangesAsync(Cancellation);
            await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(30));
        }

        await rightAsync();
        await daemon.RebuildProjectionAsync("Baskets", Cancellation);
        await rightAsync();

        async Task rightAsync()
        {
            await using var query = store.QuerySession();
            (await query.LoadAsync<StageBasket>(basket, Cancellation)).ShouldNotBeNull().Lines.ShouldBe(["c", "d"]);
            (await query.LoadAsync<StageBasketAccount>(basket, Cancellation)).ShouldNotBeNull().Paid.ShouldBe(7);
        }
    }

    // Written by a 10.8 alpha, whose tables had no such column
    [Fact]
    public async Task rows_from_before_the_deletions_were_kept_are_refused()
    {
        await using (var before = DocumentStore.For(opts => configure(opts, true)))
        {
            await before.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        }

        await executeAsync(
            $"alter table {Schema}.mt_rebuild_output drop column deleted_before; " +
            $"alter table {Schema}.mt_rebuild_input drop column deleted_before; " +
            $"insert into {Schema}.mt_rebuild_output (shard_name, tenant_id, identity, position, deleted) values ('Old:All', '*DEFAULT*', 'one', 1, false); " +
            $"insert into {Schema}.mt_rebuild_input (shard_name, tenant_id, identity, from_shard, from_tenant_id, from_identity, position, deleted) values ('Reader:All', '*DEFAULT*', 'two', 'Old:All', '*DEFAULT*', 'one', 1, false)");

        await using var store = DocumentStore.For(opts => configure(opts, true));
        await Should.ThrowAsync<Exception>(() => store.Storage.Database.AssertDatabaseMatchesConfigurationAsync(Cancellation));
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync(Cancellation);

        var events = (JasperFx.Events.IEventStore<IDocumentOperations, IQuerySession>)store;
        var source = events.RebuildByIdentitySourceFor((JasperFx.Events.IEventDatabase)store.Storage.Database);
        var old = new ShardName("Old");
        (await Should.ThrowAsync<InvalidOperationException>(() =>
                source.ReadOutputsAsync(old, null, 10, Cancellation)))
            .Message.ShouldContain("Start the rebuild of the composite again");

        // A rebuild that starts again removes them first
        await source.DeleteInputsAndOutputsAsync([old], [new ShardName("Reader")], Cancellation);
        (await source.ReadOutputsAsync(old, null, 10, Cancellation)).ShouldBeEmpty();
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Cancellation);
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Cancellation);
    }
}
