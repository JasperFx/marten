using System;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests.Composites;

public record ParcelSent(string To);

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
}
