using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using Marten;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs
{
    /// <summary>
    ///     #6539: two event classes with the same name in different namespaces get the same event type name. A store
    ///     that knows only one of them reads the stored events of the other as its own, and a projection applies them.
    ///     That stays as it is, because it is also how a moved or renamed class keeps working, but when the stored class
    ///     still exists a warning names both classes and the way out.
    /// </summary>
    public class Bug_6539_another_class_with_the_same_event_type_name: OneOffConfigurationsContext
    {
        [Fact]
        public async Task reading_events_of_another_class_with_the_same_name_writes_one_warning()
        {
            // One application appends the warehouse's event
            StoreOptions(opts => opts.Events.AddEventType<Bug6539Warehouse.ItemShipped>());

            var streamId = Guid.NewGuid();
            await using (var session = theStore.LightweightSession())
            {
                session.Events.StartStream(streamId, new Bug6539Warehouse.ItemShipped("A-1", 5),
                    new Bug6539Warehouse.ItemShipped("A-2", 2));
                await session.SaveChangesAsync();
            }

            // Another one only knows the shop's event with the same class name
            var logger = new RecordingLogger6539();
            using var reader = SeparateStore(opts =>
            {
                opts.Logger(new DefaultMartenLogger(logger));
                opts.Events.AddEventType<Bug6539Shop.ItemShipped>();
            });

            await using var query = reader.QuerySession();

            // No change in behaviour: the events are still read as the shop's class and applied
            var shipment = await query.Events.AggregateStreamAsync<Bug6539Shipment>(streamId);
            shipment.ShouldNotBeNull();
            shipment.Quantity.ShouldBe(7);

            (await query.Events.FetchStreamAsync(streamId)).Count.ShouldBe(2);

            // One warning for the pair, however many rows and reads
            var warning = logger.Warnings.Where(x => x.Contains("marten#6539")).ShouldHaveSingleItem();
            warning.ShouldContain(typeof(Bug6539Warehouse.ItemShipped).FullNameInCode());
            warning.ShouldContain(typeof(Bug6539Shop.ItemShipped).FullNameInCode());
            warning.ShouldContain("AddEventType");
            warning.ShouldContain("MapEventType");
        }

        [Theory]
        [InlineData("Bug6539Gone.ItemShipped, Bug6539GoneAssembly")]
        [InlineData(null)]
        public async Task a_moved_class_or_the_same_class_written_another_way_writes_no_warning(string? storedName)
        {
            var logger = new RecordingLogger6539();
            StoreOptions(opts =>
            {
                opts.Logger(new DefaultMartenLogger(logger));
                opts.Events.AddEventType<Bug6539Shop.ItemShipped>();
            });

            var streamId = Guid.NewGuid();
            await using (var session = theStore.LightweightSession())
            {
                session.Events.StartStream(streamId, new Bug6539Shop.ItemShipped("A-1", 5));
                await session.SaveChangesAsync();
            }

            // A class that no longer loads (moved or renamed), or the same class assembly qualified
            storedName ??= typeof(Bug6539Shop.ItemShipped).AssemblyQualifiedName!;
            await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
            {
                await conn.OpenAsync();
                await using var command = conn.CreateCommand();
                command.CommandText = $"update {SchemaName}.mt_events set mt_dotnet_type = @name";
                command.Parameters.AddWithValue("name", storedName);
                await command.ExecuteNonQueryAsync();
            }

            await using var query = theStore.QuerySession();
            var events = await query.Events.FetchStreamAsync(streamId);
            events.Single().Data.ShouldBeOfType<Bug6539Shop.ItemShipped>().Quantity.ShouldBe(5);

            logger.Warnings.ShouldNotContain(x => x.Contains("marten#6539"));
        }

        private class RecordingLogger6539: ILogger
        {
            private readonly ConcurrentQueue<string> _warnings = new();

            public string[] Warnings => _warnings.ToArray();

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                {
                    _warnings.Enqueue(formatter(state, exception));
                }
            }
        }
    }

    public class Bug6539Shipment
    {
        public Guid Id { get; set; }
        public int Quantity { get; set; }

        public void Apply(Bug6539Shop.ItemShipped e) => Quantity += e.Quantity;
    }
}

namespace EventSourcingTests.Bugs.Bug6539Warehouse
{
    public record ItemShipped(string Sku, int Quantity);
}

namespace EventSourcingTests.Bugs.Bug6539Shop
{
    public record ItemShipped(string Sku, int Quantity);
}
