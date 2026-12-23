using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Exceptions;
using Marten.Schema;
using Marten.Services;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: a multi-stream projection, with and without tenants, and with sub classes
/// </summary>
public class a_multi_stream_projection_with_two_versions: KeepPriorVersionContext
{
    private static PerLabelProjection projection(string release, uint version, uint? prior)
    {
        var projection = new PerLabelProjection(release) { Version = version };
        if (prior.HasValue) projection.KeepPriorVersion(prior.Value);
        return projection;
    }

    private async Task add(string tenant, string label, int amount)
    {
        await using var session = tenant == null ? theStore.LightweightSession() : theStore.LightweightSession(tenant);
        session.Events.StartStream(Guid.NewGuid(), new Sold(label, amount));
        await session.SaveChangesAsync();
    }

    private async Task<string> read(string tenant, string label, params ProjectionVersionSelector[] versions)
    {
        var options = Reading(versions);
        options.TenantId = tenant ?? options.TenantId;
        await using var session = theStore.LightweightSession(options);

        var loaded = await session.LoadAsync<PerLabel>(label);
        var queried = await session.Query<PerLabel>().SingleOrDefaultAsync(x => x.Id == label);
        var subClass = await session.Query<BigPerLabel>().SingleOrDefaultAsync(x => x.Id == label);

        // Conjoined tenants are in the same table, so SQL written by hand has to filter them
        var sql = $"select data ->> 'WrittenBy' from {session.Schema.For<PerLabel>()} where id = ?";
        var byHand = tenant == null
            ? await session.QueryAsync<string>(sql, label)
            : await session.ForTenant(tenant).QueryAsync<string>(sql + " and tenant_id = ?", label, tenant);
        byHand.SingleOrDefault().ShouldBe(loaded?.WrittenBy);

        // A sub class is in the table of its root
        session.Schema.For<BigPerLabel>().ShouldBe(session.Schema.For<PerLabel>());
        if (tenant != null) session.ForTenant(tenant).Schema.For<PerLabel>().ShouldBe(session.Schema.For<PerLabel>());

        queried?.Total.ShouldBe(loaded.Total);
        subClass?.Total.ShouldBe(loaded.Total);
        return loaded == null ? null : $"{loaded.GetType().Name} {loaded.Total} by {loaded.WrittenBy}";
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task both_versions(bool tenants, bool partitioned)
    {
        void configure(StoreOptions opts)
        {
            opts.Schema.For<PerLabel>().AddSubClass<BigPerLabel>();
            if (!tenants) return;

            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Policies.AllDocumentsAreMultiTenanted();
            if (!partitioned) return;

            opts.Events.UseTenantPartitionedEvents = true;
            opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
        }

        string[] ids = tenants ? ["one", "two"] : [null];

        StoreOptions(opts =>
        {
            configure(opts);
            opts.Projections.Add(projection("release 1", 1, null), ProjectionLifecycle.Async);
        });

        if (partitioned) await theStore.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, ids);

        foreach (var tenant in ids)
        {
            await add(tenant, "blue", 1);
            await add(tenant, "blue", 2);
        }

        await CatchUp();

        NextRelease(opts =>
        {
            configure(opts);
            opts.Projections.Add(projection("release 2", 2, 1), ProjectionLifecycle.Async);
        });

        foreach (var tenant in ids)
        {
            (await read(tenant, "blue")).ShouldBe("PerLabel 3 by release 1");
            await Should.ThrowAsync<ProjectionVersionNotReadyException>(() =>
                read(tenant, "blue", ProjectionVersionSelector.New("PerLabel")));
        }

        await CatchUp();

        foreach (var tenant in ids)
        {
            (await read(tenant, "blue")).ShouldBe("PerLabel 3 by release 1");
            (await read(tenant, "blue", ProjectionVersionSelector.New("PerLabel")))
                .ShouldBe("PerLabel 3 by release 2");
        }

        await add(ids.Last(), "blue", 100);
        await CatchUp();

        // Now both are written by the current code
        (await read(ids.Last(), "blue")).ShouldBe("BigPerLabel 103 by release 2");
        (await read(ids.Last(), "blue", ProjectionVersionSelector.New("PerLabel")))
            .ShouldBe("BigPerLabel 103 by release 2");

        if (tenants) (await read("one", "blue")).ShouldBe("PerLabel 3 by release 1");
    }
}

public record Sold(string Label, int Amount);

public class PerLabel
{
    public string Id { get; set; }
    public int Total { get; set; }
    public string WrittenBy { get; set; }
}

public class BigPerLabel: PerLabel;

public partial class PerLabelProjection: MultiStreamProjection<PerLabel, string>
{
    private readonly string _release;

    public PerLabelProjection(string release)
    {
        _release = release;
        Name = "PerLabel";
        Identity<Sold>(x => x.Label);
    }

    public override PerLabel Evolve(PerLabel snapshot, string id, IEvent e)
    {
        var total = (snapshot?.Total ?? 0) + ((Sold)e.Data).Amount;
        var next = total > 100 ? new BigPerLabel() : new PerLabel();
        next.Id = id;
        next.Total = total;
        next.WrittenBy = _release;
        return next;
    }
}

/// <summary>
///     marten#6420: a tenant that arrives while two versions run needs a partition in both tables
/// </summary>
public class documents_partitioned_by_tenant_with_two_versions: KeepPriorVersionContext
{
    [Fact]
    public async Task a_tenant_that_is_added_meanwhile()
    {
        static void configure(StoreOptions opts)
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Policies.AllDocumentsAreMultiTenanted();
            opts.Policies.PartitionMultiTenantedDocumentsUsingMartenManagement("tenants");
        }

        Release1(configure);
        await theStore.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "one");
        await append("one");
        await CatchUp();

        Release2(opts =>
        {
            configure(opts);
            opts.Schema.For<Tally>().Duplicate(x => x.Label);
        });
        await theStore.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "two");
        await append("two");
        await CatchUp();

        foreach (var (tenant, prior) in new[] { ("one", "release 1"), ("two", "release 2") })
        {
            var options = Reading();
            options.TenantId = tenant;
            await using var served = theStore.QuerySession(options);
            (await served.Query<Tally>().SingleAsync(x => x.Label == "blue")).WrittenBy.ShouldBe(prior);

            options = Reading(ProjectionVersionSelector.New("Tally"));
            options.TenantId = tenant;
            await using var building = theStore.QuerySession(options);
            (await building.Query<Tally>().SingleAsync(x => x.Label == "blue")).WrittenBy.ShouldBe("release 2");
        }

        (await ColumnsOf("mt_doc_tally")).ShouldNotContain("label character varying");

        async Task append(string tenant)
        {
            await using var session = theStore.LightweightSession(tenant);
            session.Events.StartStream(Guid.NewGuid(), new Counted(1), new Labelled("blue"));
            await session.SaveChangesAsync();
        }
    }
}

/// <summary>
///     marten#6420: a rebuild is of the version the code moves to
/// </summary>
public class rebuilding_with_a_kept_prior_version: KeepPriorVersionContext
{
    private readonly Guid _stream = Guid.NewGuid();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task leaves_the_prior_version_alone(bool bulkCopy)
    {
        Release1();
        await Append(_stream, new Counted(1), new Counted(2));
        await CatchUp();

        Release2(opts => opts.Projections.RebuildWithBulkCopy = bulkCopy);
        await CatchUp();

        // Would be gone after a rebuild
        await Scalar($"insert into {SchemaName}.mt_doc_tally (id, data, mt_dotnet_type) values ('{Guid.NewGuid()}', '{{\"Total\": 99}}', 'x')");
        await Scalar($"insert into {SchemaName}.mt_doc_tally_2 (id, data, mt_dotnet_type) values ('{Guid.NewGuid()}', '{{\"Total\": 99}}', 'x')");
        await using (var session = theStore.QuerySession(Reading(ProjectionVersionSelector.New("Tally"))))
        {
            (await session.Query<Tally>().CountAsync()).ShouldBe(2);
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync("Tally", CancellationToken.None);

        (await List($"select data ->> 'Total' from {SchemaName}.mt_doc_tally order by 1")).ShouldBe(["3", "99"]);
        (await List($"select (data ->> 'Total') || (data ->> 'WrittenBy') from {SchemaName}.mt_doc_tally_2"))
            .ShouldBe(["3release 2"]);
        (await List($"select name from {SchemaName}.mt_event_progression where name like 'Tally%' order by 1"))
            .ShouldBe(["Tally:All", "Tally:V2:All"]);
    }

    [Fact]
    public async Task makes_the_new_version_not_ready_until_it_is_done()
    {
        Release1();
        await Append(_stream, new Counted(1));
        await CatchUp();
        var projection = new FailingTallyProjection { Version = 2 };
        projection.KeepPriorVersion(1);
        NextRelease(opts => opts.Projections.Add(projection, ProjectionLifecycle.Async));
        await CatchUp();

        await using (var session = theStore.QuerySession(Reading(ProjectionVersionSelector.New("Tally"))))
        {
            await session.LoadAsync<Tally>(_stream);
        }

        // A rebuild that gets nowhere
        projection.Fails = true;
        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await Should.ThrowAsync<Exception>(() => daemon.RebuildProjectionAsync("Tally", CancellationToken.None));
        }

        await using (var session = theStore.QuerySession(Reading(ProjectionVersionSelector.New("Tally"))))
        {
            await Should.ThrowAsync<ProjectionVersionNotReadyException>(() => session.LoadAsync<Tally>(_stream));
        }

        projection.Fails = false;
        await CatchUp();
        await using (var session = theStore.QuerySession(Reading(ProjectionVersionSelector.New("Tally"))))
        {
            (await session.LoadAsync<Tally>(_stream)).Total.ShouldBe(1);
        }
    }
}

public partial class FailingTallyProjection: SingleStreamProjection<Tally, Guid>
{
    public FailingTallyProjection() => Name = "Tally";

    public bool Fails { get; set; }

    public override Tally Evolve(Tally snapshot, Guid id, IEvent e)
        => Fails
            ? throw new InvalidOperationException("not today")
            : new Tally { Id = id, Total = (snapshot?.Total ?? 0) + ((Counted)e.Data).Amount };
}

/// <summary>
///     marten#6420: what else has to know about both tables
/// </summary>
public class the_store_around_two_versions: KeepPriorVersionContext
{
    private readonly Guid _stream = Guid.NewGuid();

    private async Task startRelease2(Action<StoreOptions> release2 = null)
    {
        Release1();
        await Append(_stream, new Counted(1), new Counted(2));
        await CatchUp();
        Release2(release2);
        await CatchUp();
    }

    private async Task<(long, long)> counts() => (
        (long)await Scalar($"select count(*) from {SchemaName}.mt_doc_tally"),
        (long)await Scalar($"select count(*) from {SchemaName}.mt_doc_tally_2"));

    [Fact]
    public async Task cleaning_documents_cleans_both()
    {
        await startRelease2();
        (await counts()).ShouldBe((1, 1));

        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Tally));

        (await counts()).ShouldBe((0, 0));
    }

    [Fact]
    public async Task resetting_all_data()
    {
        await startRelease2();
        await theStore.Advanced.ResetAllData();
        (await counts()).ShouldBe((0, 0));

        // There are no events, so there is nothing to wait for
        await using var session = theStore.QuerySession(Reading(ProjectionVersionSelector.New("Tally")));
        (await session.LoadAsync<Tally>(_stream)).ShouldBeNull();
    }

    [Fact]
    public async Task waiting_for_the_version_the_session_reads()
    {
        // Version 1 follows version 2, until it is clear that version 2 stands still
        await startRelease2(opts =>
        {
            opts.Projections.VersionComparisonTime = 100.Milliseconds();
            opts.Projections.VersionTakeoverTime = 1.Seconds();
        });

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(20.Seconds());
        await daemon.StopAgentAsync("Tally:V2:All");

        await Append(_stream, new Counted(4));

        // Version 1 goes on. Version 2 does not
        await using (var session = theStore.QuerySession())
        {
            (await session.QueryForNonStaleData<Tally>(20.Seconds()).SingleAsync()).Total.ShouldBe(7);
        }

        await using (var session = theStore.QuerySession(Reading(ProjectionVersionSelector.New("Tally"))))
        {
            await Should.ThrowAsync<TimeoutException>(() =>
                session.QueryForNonStaleData<Tally>(1.Seconds()).SingleAsync());
        }
    }

    [Fact]
    public async Task a_new_database_gets_both_tables_and_the_schema_is_complete()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Add(new TallyProjection("release 2") { Version = 2 }.Keeping(1),
                ProjectionLifecycle.Async);
            opts.Schema.For<Tally>().Index(x => x.Label, x => x.Name = "idx_label_2");
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        (await IndexesOf("mt_doc_tally")).ShouldContain("idx_label_1");
        (await IndexesOf("mt_doc_tally_2")).ShouldContain("idx_label_2");
    }

    [Fact]
    public void an_index_with_one_name_for_both_versions()
    {
        Should.Throw<InvalidProjectionException>(() => StoreOptions(opts =>
            {
                opts.Projections.Add(new TallyProjection("release 2") { Version = 2 }.Keeping(1),
                    ProjectionLifecycle.Async);
                opts.Schema.For<Tally>().Index(x => x.Label, x => x.Name = "idx_label");
            }))
            .Message.ShouldContain("put the version in the name, for example 'idx_label_2'");
    }

    [Fact]
    public void documents_that_are_stored_elsewhere()
    {
        Should.Throw<InvalidProjectionException>(() => StoreOptions(opts =>
            {
                opts.Projections.Add(new TallyProjection("release 2") { Version = 2 }.Keeping(1),
                    ProjectionLifecycle.Async);
                opts.CustomProjectionStorageProviders[typeof(Tally)] = (_, _) => null;
            }))
            .Message.ShouldContain("KeepPriorVersion() is not supported there");
    }

    [Fact]
    public async Task without_a_prior_version_nothing_is_added_to_the_schema()
    {
        StoreOptions(opts => opts.Projections.Add(new TallyProjection("release 2") { Version = 2 },
            ProjectionLifecycle.Async));

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        (await List($"select tablename from pg_tables where schemaname = '{SchemaName}'"))
            .Where(x => x.StartsWith("mt_doc_tally")).ShouldBe(["mt_doc_tally_2"]);
        theStore.Options.Projections.KeptProjections().ShouldBeEmpty();
    }
}

/// <summary>
///     marten#6420: an additional store, with its own start and its own versions
/// </summary>
public class an_ancillary_store_with_two_versions: KeepPriorVersionContext
{
    public interface ITallies: IDocumentStore;

    private Task<IHost> start(TallyProjection projection) => Host.CreateDefaultBuilder()
        .ConfigureServices(services =>
        {
            services.AddMarten(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.DatabaseSchemaName = SchemaName + "_main";
                opts.DisableNpgsqlLogging = true;
            });
            services.AddMartenStore<ITallies>(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.DatabaseSchemaName = SchemaName;
                opts.DisableNpgsqlLogging = true;
                opts.Projections.Add(projection, ProjectionLifecycle.Async);
            }).AddAsyncDaemon(DaemonMode.Disabled);
        }).StartAsync();

    [Fact]
    public async Task dropping_the_prior_version_too_early()
    {
        var stream = Guid.NewGuid();
        Release1();
        await Append(stream, new Counted(1));
        await CatchUp();

        using (var host = await start(new TallyProjection("release 2") { Version = 2 }.Keeping(1)))
        {
            await using var session = host.Services.GetRequiredService<ITallies>().QuerySession();
            (await session.LoadAsync<Tally>(stream)).WrittenBy.ShouldBe("release 1");
            await host.StopAsync();
        }

        await Should.ThrowAsync<ProjectionVersionNotServedException>(() =>
            start(new TallyProjection("release 3") { Version = 2 }));
    }

    [Fact]
    public async Task hand_written_sql()
    {
        var stream = Guid.NewGuid();
        Release1();
        await Append(stream, new Counted(1));
        await CatchUp();

        using var host = await start(new TallyProjection("release 2") { Version = 2 }.Keeping(1));
        var store = host.Services.GetRequiredService<ITallies>();

        (await read()).ShouldBe("release 1");
        (await read(ProjectionVersionSelector.NewestReady("Tally"))).ShouldBe("release 1");
        await Should.ThrowAsync<ProjectionVersionNotReadyException>(() => read(ProjectionVersionSelector.New("Tally")));

        using (var daemon = await store.BuildProjectionDaemonAsync())
        {
            await daemon.CatchUpAsync(CancellationToken.None);
        }

        (await read()).ShouldBe("release 1");
        (await read(ProjectionVersionSelector.New("Tally"))).ShouldBe("release 2");
        await host.StopAsync();

        async Task<string> read(params ProjectionVersionSelector[] versions)
        {
            await using var session = store.QuerySession(Reading(versions));
            return (await session.QueryAsync<string>(
                $"select data ->> 'WrittenBy' from {session.Schema.For<Tally>()} where id = ?", stream)).Single();
        }
    }
}

/// <summary>
///     marten#6420: a projection from the container is wrapped, and runs with a scope of its own
/// </summary>
public class a_projection_with_services_and_two_versions: KeepPriorVersionContext
{
    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    public async Task both_versions(ServiceLifetime lifetime)
    {
        var stream = Guid.NewGuid();
        StoreOptions(opts => opts.Projections.Add(new ServedTallyProjection(new Release("release 1")),
            ProjectionLifecycle.Async));
        await Append(stream, new Counted(1));
        await CatchUp();

        using var host = await Host.CreateDefaultBuilder().ConfigureServices(services =>
        {
            services.AddSingleton(new Release("release 2", 2, 1));
            services.AddMarten(opts =>
                {
                    opts.Connection(ConnectionSource.ConnectionString);
                    opts.DatabaseSchemaName = SchemaName;
                    opts.DisableNpgsqlLogging = true;
                })
                .AddProjectionWithServices<ServedTallyProjection>(ProjectionLifecycle.Async, lifetime)
                .AddAsyncDaemon(DaemonMode.Solo);
        }).StartAsync();

        var store = host.Services.GetRequiredService<IDocumentStore>();
        await store.WaitForNonStaleProjectionDataAsync(20.Seconds());

        await using (var session = store.QuerySession())
        {
            (await session.LoadAsync<Tally>(stream)).WrittenBy.ShouldBe("release 1");
        }

        await UntilReady(store, "ServedTally", 2);
        await using (var session = store.QuerySession(Reading(ProjectionVersionSelector.New("ServedTally"))))
        {
            (await session.LoadAsync<Tally>(stream)).WrittenBy.ShouldBe("release 2");
        }

        await host.StopAsync();
    }
}

public record Release(string Name, uint Version = 1, uint? PriorVersion = null);

public partial class ServedTallyProjection: SingleStreamProjection<Tally, Guid>
{
    private readonly Release _release;

    public ServedTallyProjection(Release release)
    {
        _release = release;
        Name = "ServedTally";
        Version = release.Version;
        if (release.PriorVersion is { } prior) KeepPriorVersion(prior);
    }

    public override Tally Evolve(Tally snapshot, Guid id, IEvent e) => new()
    {
        Id = id, Total = (snapshot?.Total ?? 0) + ((Counted)e.Data).Amount, WrittenBy = _release.Name
    };
}

/// <summary>
///     marten#6420: the new version is ready when it has caught up in every database
/// </summary>
public class two_versions_in_several_databases: IAsyncLifetime
{
    private const string Schema = "two_versions_in_several";
    private readonly Guid _stream = Guid.NewGuid();

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();

        // Where the store keeps the state of the versions
        await conn.DropSchemaAsync(Schema);

        foreach (var name in new[] { "kept_one", "kept_two" })
        {
            await conn.CreateCommand($"drop database if exists {name} with (force)").ExecuteNonQueryAsync();
        }

        // Where the state of the versions is, which is not one of the two
        await conn.DropSchemaAsync(Schema);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static Task<IHost> start(TallyProjection projection) => Host.CreateDefaultBuilder()
        .ConfigureServices(services => services.AddMarten(opts =>
        {
            opts.DatabaseSchemaName = Schema;
            opts.DisableNpgsqlLogging = true;
            opts.MultiTenantedWithSingleServer(ConnectionSource.ConnectionString,
                x => x.WithTenants("kept_one", "kept_two"));
            // Older than the table of version 1
            if (projection.Version > 1) opts.Schema.For<Tally>().Duplicate(x => x.Label);
            opts.Projections.Add(projection, ProjectionLifecycle.Async);
        }))
        .StartAsync();

    private static async Task catchUp(IDocumentStore store, string tenant)
    {
        using var daemon = await store.BuildProjectionDaemonAsync(tenant);
        await daemon.CatchUpAsync(CancellationToken.None);
    }

    private static async Task<string> read(IDocumentStore store, string tenant, Guid id,
        params ProjectionVersionSelector[] versions)
    {
        var options = new SessionOptions { TenantId = tenant };
        foreach (var version in versions) options.ProjectionVersions.Add(version);
        await using var session = store.QuerySession(options);

        var writtenBy = (await session.Query<Tally>().SingleAsync(x => x.Label == "blue" && x.Id == id)).WrittenBy;
        (await session.QueryAsync<string>($"select data ->> 'WrittenBy' from {session.Schema.For<Tally>()} where id = ?",
            id)).ShouldHaveSingleItem().ShouldBe(writtenBy);
        return writtenBy;
    }

    [Fact]
    public async Task one_database_is_enough_to_find_out_that_nothing_was_ever_kept()
    {
        // The second database is not there, which is only noticed by asking it
        using var host = await start(new TallyProjection("release 1") { Version = 2 });
        var store = (DocumentStore)host.Services.GetRequiredService<IDocumentStore>();
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand("drop database if exists kept_two with (force)").ExecuteNonQueryAsync();
        }

        var rollouts = ProjectionRollouts.For(store, new ProjectionRolloutStorage(store.Options), NullLogger.Instance);
        await new ProjectionVersionSets(store, rollouts).StartAsync(CancellationToken.None);
        await host.StopAsync();
    }

    [Fact]
    public async Task ready_in_all_of_them_or_not_ready()
    {
        using (var host = await start(new TallyProjection("release 1")))
        {
            var store = host.Services.GetRequiredService<IDocumentStore>();
            foreach (var tenant in new[] { "kept_one", "kept_two" })
            {
                await using var session = store.LightweightSession(tenant);
                session.Events.Append(_stream, new Counted(1), new Labelled("blue"));
                await session.SaveChangesAsync();
                await catchUp(store, tenant);
            }

            await host.StopAsync();
        }

        using (var host = await start(new TallyProjection("release 2") { Version = 2 }.Keeping(1)))
        {
            var store = host.Services.GetRequiredService<IDocumentStore>();
            await catchUp(store, "kept_one");

            (await read(store, "kept_one", _stream)).ShouldBe("release 1");
            await Should.ThrowAsync<ProjectionVersionNotReadyException>(() =>
                read(store, "kept_one", _stream, ProjectionVersionSelector.New("Tally")));

            // Dropping version 1 would leave the second database without data
            (await Should.ThrowAsync<ProjectionVersionNotServedException>(() =>
                    start(new TallyProjection("release 3") { Version = 2 })))
                .ServedVersion.ShouldBe(1u);

            await catchUp(store, "kept_two");
            (await read(store, "kept_one", _stream, ProjectionVersionSelector.New("Tally"))).ShouldBe("release 2");
            (await read(store, "kept_two", _stream)).ShouldBe("release 1");

            await host.StopAsync();
        }

        using (var host = await start(new TallyProjection("release 3") { Version = 2 }))
        {
            (await read(host.Services.GetRequiredService<IDocumentStore>(), "kept_two", _stream))
                .ShouldBe("release 2");
            await host.StopAsync();
        }
    }
}
