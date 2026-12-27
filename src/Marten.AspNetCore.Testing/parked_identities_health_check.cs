using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events;
using Marten.Events.Daemon;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;

namespace Marten.AspNetCore.Testing;

public record ParkedHealthWeighed(bool Poison);

public class ParkedHealthWeighIn
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(ParkedHealthWeighed e)
    {
        if (e.Poison) throw new InvalidOperationException("Can't weigh this one");
        Count++;
    }
}

public record ParkedHealthOpened(string Code);

public record ParkedHealthRead(bool Poison);

/// <summary>marten#6132: the same weigh-ins, on an aggregate with a natural key.</summary>
public class ParkedHealthScale
{
    public Guid Id { get; set; }

    [NaturalKey]
    public string Code { get; set; } = null!;

    public int Count { get; set; }

    [NaturalKeySource]
    public void Apply(ParkedHealthOpened e) => Code = e.Code;

    public void Apply(ParkedHealthRead e)
    {
        if (e.Poison) throw new InvalidOperationException("Can't read this one");
        Count++;
    }
}

public interface IParkedHealthStore: IDocumentStore;

/// <summary>
///     marten#6122: the parked identities health check lists parked identities with their natural keys, and each store
///     gets its own check. The hosts are built and never started, so the only daemon running is the one each test
///     builds.
/// </summary>
public class parked_identities_health_check
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static void configure(StoreOptions opts, string schema)
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = schema;
        opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Park;
        opts.Projections.Snapshot<ParkedHealthWeighIn>(SnapshotLifecycle.Async);
    }

    private static IHost buildHost(Action<IServiceCollection> configure)
        => Host.CreateDefaultBuilder().ConfigureServices(configure).Build();

    private static async Task<IDocumentStore> resetAsync(IDocumentStore store)
    {
        await store.Advanced.Clean.CompletelyRemoveAllAsync(Token);
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        return store;
    }

    private static async Task weighAsync(IDocumentStore store, Guid stream, params bool[] poison)
    {
        await using var session = store.LightweightSession();
        session.Events.StartStream<ParkedHealthWeighIn>(stream, poison.Select(x => (object)new ParkedHealthWeighed(x)).ToArray());
        await session.SaveChangesAsync(Token);
    }

    private static async Task<HealthReportEntry> probeAsync(IHost host, string name)
    {
        var report = await host.Services.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(x => x.Name == name, Token);
        return report.Entries[name];
    }

    // jasperfx#1532: Degraded while an identity is parked and Healthy again after a discard, at most ten identities
    // listed per projection, and Unhealthy while a shard is paused at the parking cap are facts of the shared
    // ProjectionLagHealthCheckCompliance now, over the registration AddMartenParkedIdentitiesHealthCheck() adds. What
    // stays here: natural keys in the listing, and the registration API (names, tags, AddMartenStore).

    [Fact]
    public async Task the_detail_lists_the_first_parked_identities_with_their_natural_keys()
    {
        using var host = buildHost(services =>
        {
            services.AddMarten(opts =>
            {
                configure(opts, "parked_health_keys");
                opts.Projections.Snapshot<ParkedHealthScale>(SnapshotLifecycle.Async);
            });

            #region sample_registering_the_parked_identities_health_check

            services.AddHealthChecks().AddMartenParkedIdentitiesHealthCheck();

            #endregion
        });

        var store = await resetAsync(host.Services.GetRequiredService<IDocumentStore>());

        // Eleven scales with a natural key that fail, one past the ten the check lists by name
        var scales = Enumerable.Range(1, 11).Select(_ => Guid.NewGuid()).ToArray();
        await using (var session = store.LightweightSession())
        {
            for (var i = 0; i < scales.Length; i++)
            {
                session.Events.StartStream<ParkedHealthScale>(scales[i], new ParkedHealthOpened($"SCALE-{i + 1}"),
                    new ParkedHealthRead(true));
            }

            await session.SaveChangesAsync(Token);
        }

        // And one weigh-in without a natural key
        var weighIn = Guid.NewGuid();
        await weighAsync(store, weighIn, true);

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        try
        {
            await store.WaitForNonStaleProjectionDataAsync(30.Seconds());

            var degraded = await probeAsync(host, "ParkedIdentitiesHealthCheck");
            degraded.Status.ShouldBe(HealthStatus.Degraded);
            degraded.Tags.ShouldContain("Parked");

            // The counts are the same as ever
            var description = degraded.Description.ShouldNotBeNull();
            description.ShouldContain("12 projection identities are parked");
            description.ShouldContain("ParkedHealthScale (tenant *DEFAULT*): 11");
            description.ShouldContain("ParkedHealthWeighIn (tenant *DEFAULT*): 1");

            #region sample_parked_identities_in_the_health_check_data

            // The first ten parked identities of each projection, as "id (natural key)" when there's a key
            var listed = (string[])degraded.Data["ParkedHealthScale"];

            #endregion

            listed.Length.ShouldBe(10);
            listed.ShouldAllBe(x => scales.Any(s => x.StartsWith(s.ToString("D") + " (SCALE-")));

            var first = listed[0];
            description.ShouldContain($"ParkedHealthScale: {first}, ");
            description.ShouldContain(" and 1 more");

            degraded.Data["ParkedHealthWeighIn"].ShouldBeOfType<string[]>().ShouldHaveSingleItem()
                .ShouldBe(weighIn.ToString("D"));
            description.ShouldContain($"ParkedHealthWeighIn: {weighIn:D}");
        }
        finally
        {
            await daemon.StopAllAsync();
        }
    }

    [Fact]
    public async Task a_store_registered_through_AddMartenStore_gets_its_own_check()
    {
        using var host = buildHost(services =>
        {
            services.AddMartenStore<IParkedHealthStore>(opts => configure(opts, "parked_health_ancillary"));
            services.AddHealthChecks().AddMartenParkedIdentitiesHealthCheck<IParkedHealthStore>();
        });

        var store = await resetAsync(host.Services.GetRequiredService<IParkedHealthStore>());

        var stream = Guid.NewGuid();
        await weighAsync(store, stream, true);

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        try
        {
            await store.WaitForNonStaleProjectionDataAsync(30.Seconds());

            var entry = await probeAsync(host, $"ParkedIdentitiesHealthCheck:{nameof(IParkedHealthStore)}");
            entry.Status.ShouldBe(HealthStatus.Degraded);
            entry.Tags.ShouldContain(nameof(IParkedHealthStore));
        }
        finally
        {
            await daemon.StopAllAsync();
        }
    }
}
