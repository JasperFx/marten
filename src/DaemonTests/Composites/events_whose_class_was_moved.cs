using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.Composites;

public record ParcelSent(string To);

public record ParcelLost(string To);

public class Parcel
{
    public Guid Id { get; set; }
    public string To { get; set; }
}

public partial class ParcelProjection: SingleStreamProjection<Parcel, Guid>
{
    public Parcel Create(ParcelSent e) => new() { To = e.To };
}

/// <summary>
///     An event is stored with its alias and with the name of its class. When the class is gone, the alias finds the new one,
///     if anybody registered it. A projection does that for its events. The members of a composite didn't, so the daemon
///     skipped the events and the composite moved on without them.
/// </summary>
public class events_whose_class_was_moved: OneOffConfigurationsContext
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task are_applied(bool composite)
    {
        void configure(StoreOptions opts)
        {
            if (composite) opts.Projections.CompositeProjectionFor("Parcels", x => x.Add<ParcelProjection>());
            else opts.Projections.Add<ParcelProjection>(ProjectionLifecycle.Async);
        }

        var stream = Guid.NewGuid();
        var before = StoreOptions(configure);
        await using (var session = before.LightweightSession())
        {
            session.Events.StartStream(stream, new ParcelSent("Oslo"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand($"update {SchemaName}.mt_events set mt_dotnet_type = 'Earlier.ParcelSent, Earlier'", conn);
            (await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        }

        // The next process, which has stored nothing yet
        using var after = SeparateStore(configure);
        using var daemon = await after.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        await using var query = after.QuerySession();
        (await query.LoadAsync<Parcel>(stream, TestContext.Current.CancellationToken)).ShouldNotBeNull().To.ShouldBe("Oslo");
    }

    // The alias of an event is made when its type is registered. A composite that did that at once would fix the aliases
    // before the application says how it names its events
    [Fact]
    public async Task the_naming_style_can_be_set_after_the_composite()
    {
        var store = StoreOptions(opts =>
        {
            opts.Projections.CompositeProjectionFor("Parcels", x => x.Add<ParcelProjection>());
            opts.Events.EventNamingStyle = EventNamingStyle.FullTypeName;
        });

        var stream = Guid.NewGuid();
        await using var session = store.LightweightSession();
        session.Events.StartStream(stream, new ParcelSent("Oslo"));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        var events = await session.Events.FetchStreamAsync(stream, token: TestContext.Current.CancellationToken);
        events[0].EventTypeName.ShouldBe(typeof(ParcelSent).FullName);
    }

    // The event types of such a member are known when its projection is built from the services
    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    public async Task are_applied_by_a_member_with_services(ServiceLifetime lifetime)
    {
        const string schemaName = "moved_with_services";
        IHost build() => Host.CreateDefaultBuilder().ConfigureServices(services => services.AddMarten(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = schemaName;
            opts.Projections.CompositeProjectionFor("Parcels", x => x.AddProjectionWithServices<ParcelProjection>(lifetime));
        })).Build();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await conn.DropSchemaAsync(schemaName, TestContext.Current.CancellationToken);

        var stream = Guid.NewGuid();
        using (var before = build())
        {
            await using var session = before.Services.GetRequiredService<IDocumentStore>().LightweightSession();
            session.Events.StartStream(stream, new ParcelSent("Oslo"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var command = new NpgsqlCommand($"update {schemaName}.mt_events set mt_dotnet_type = 'Earlier.ParcelSent, Earlier'", conn);
        (await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(1);

        using var after = build();
        var store = after.Services.GetRequiredService<IDocumentStore>();
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        await using var query = store.QuerySession();
        (await query.LoadAsync<Parcel>(stream, TestContext.Current.CancellationToken)).ShouldNotBeNull().To.ShouldBe("Oslo");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_alias_that_was_set_by_hand_wins(bool beforeTheComposite)
    {
        var store = StoreOptions(opts =>
        {
            if (beforeTheComposite) opts.Events.MapEventType<ParcelSent>("parcel_posted");
            opts.Projections.CompositeProjectionFor("Parcels", x => x.Add<ParcelProjection>());
            if (!beforeTheComposite) opts.Events.MapEventType<ParcelSent>("parcel_posted");
        });

        (await aliasOfAsync(store)).ShouldBe("parcel_posted");
    }

    [Fact]
    public async Task an_event_type_that_was_added_by_hand_keeps_its_alias()
    {
        var store = StoreOptions(opts =>
        {
            opts.Events.AddEventType<ParcelSent>();
            opts.Projections.CompositeProjectionFor("Parcels", x => x.Add<ParcelProjection>());
            opts.Events.EventNamingStyle = EventNamingStyle.FullTypeName;
        });

        (await aliasOfAsync(store)).ShouldBe("parcel_sent");
    }

    // The stored class is gone, and the alias it was stored with is not the one the application gave to the member's event
    [Fact]
    public async Task an_event_type_with_another_alias_set_by_hand_is_not_found()
    {
        var after = await daemonAfterAMoveAsync(opts => opts.Events.MapEventType<ParcelSent>("parcel_posted"), "parcel_sent");
        (await after.QuerySession().Query<Parcel>().CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    [Fact]
    public async Task a_type_registered_by_hand_wins_over_the_one_of_the_member()
    {
        var after = await daemonAfterAMoveAsync(opts => opts.Events.MapEventType<ParcelLost>("parcel_sent"), "parcel_sent");
        await using var query = after.QuerySession();
        (await query.Query<Parcel>().CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        (await query.Events.QueryAllRawEvents().ToListAsync(TestContext.Current.CancellationToken))
            .Select(x => x.Data).ShouldAllBe(x => x is ParcelLost);
    }

    [Fact]
    public async Task two_types_with_the_same_alias_are_both_named_in_the_log_once()
    {
        var log = new Lines();
        var after = await daemonAfterAMoveAsync(opts =>
        {
            opts.DotNetLogger = log;
            opts.Projections.CompositeProjectionFor("Two", x =>
            {
                x.Add<CrateProjection>();
                x.Add<PalletProjection>();
            });
        }, "packed");

        (await after.QuerySession().Query<Crate>().CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        log.Count(x => x.Contains("CrateEvents.Packed") && x.Contains("PalletEvents.Packed")).ShouldBe(1);
    }

    private async Task<DocumentStore> daemonAfterAMoveAsync(Action<StoreOptions> configure, string alias)
    {
        void all(StoreOptions opts)
        {
            configure(opts);
            opts.Projections.CompositeProjectionFor("Parcels", x => x.Add<ParcelProjection>());
        }

        var before = StoreOptions(all);
        await using (var session = before.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new ParcelSent("Oslo"));
            session.Events.StartStream(Guid.NewGuid(), new ParcelSent("Bergen"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"update {SchemaName}.mt_events set type = '{alias}', mt_dotnet_type = 'Earlier.Moved, Earlier'", conn);
        (await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(2);

        var after = SeparateStore(all);
        using var daemon = await after.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        return after;
    }

    private class Lines: ConcurrentQueue<string>, ILogger
    {
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter) => Enqueue(formatter(state, exception));
    }

    private static async Task<string> aliasOfAsync(DocumentStore store)
    {
        var stream = Guid.NewGuid();
        await using var session = store.LightweightSession();
        session.Events.StartStream(stream, new ParcelSent("Oslo"));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (await session.Events.FetchStreamAsync(stream, token: TestContext.Current.CancellationToken))[0].EventTypeName;
    }

    // The class of the second event is there, but nobody registered it. The one of the member has the same alias
    [Fact]
    public async Task another_event_with_the_same_alias_is_not_taken_for_it()
    {
        void configure(StoreOptions opts) => opts.Projections.CompositeProjectionFor("Crates", x => x.Add<CrateProjection>());

        var crate = Guid.NewGuid();
        var pallet = Guid.NewGuid();
        var before = StoreOptions(configure);
        await using (var session = before.LightweightSession())
        {
            session.Events.StartStream(crate, new CrateEvents.Packed("Oslo"));
            session.Events.StartStream(pallet, new PalletEvents.Packed("Bergen"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var after = SeparateStore(configure);
        using var daemon = await after.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        await using var query = after.QuerySession();
        var events = await query.Events.FetchStreamAsync(pallet, token: TestContext.Current.CancellationToken);
        events[0].Data.ShouldBeOfType<PalletEvents.Packed>();
        (await query.LoadAsync<Crate>(crate, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        (await query.LoadAsync<Crate>(pallet, TestContext.Current.CancellationToken)).ShouldBeNull();
    }
}

public static class CrateEvents
{
    public record Packed(string To);
}

public static class PalletEvents
{
    public record Packed(string To);
}

public class Crate
{
    public Guid Id { get; set; }
    public string To { get; set; }
}

public partial class CrateProjection: SingleStreamProjection<Crate, Guid>
{
    public Crate Create(CrateEvents.Packed e) => new() { To = e.To };
}

public class Pallet
{
    public Guid Id { get; set; }
    public string To { get; set; }
}

public partial class PalletProjection: SingleStreamProjection<Pallet, Guid>
{
    public Pallet Create(PalletEvents.Packed e) => new() { To = e.To };
}
