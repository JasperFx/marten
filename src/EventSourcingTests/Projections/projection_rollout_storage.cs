using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Spectre.Console;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Projections;

/// <summary>
///     #6420: Marten's own side of the projection rollouts. The seam's contract is pinned by
///     <c>ProjectionRolloutCompliance</c>; this is the table's place in schema management, what leaves it alone, a
///     schema without it, and the command line.
/// </summary>
public class projection_rollout_storage: OneOffConfigurationsContext
{
    private void configure(StoreOptions opts)
        => opts.Projections.Snapshot<RolloutTally>(SnapshotLifecycle.Async, x => x.StartWhenReleased());

    private static System.Threading.CancellationToken Token => TestContext.Current.CancellationToken;

    private ProjectionRollouts Rollouts => theStore.Advanced.ProjectionRollouts;

    [Fact]
    public async Task the_table_is_part_of_the_event_store_schema_and_does_not_drift()
    {
        // Without a version that waits: the release that has one runs next to a release that has not
        StoreOptions(opts => opts.Events.AddEventType<RolloutCounted>());

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        (await theStore.Storage.Database.SchemaTables(Token)).Select(x => x.Name)
            .ShouldContain("mt_event_projection_rollouts");
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync(Token);
    }

    [Fact]
    public async Task a_release_outlives_every_data_reset_and_a_rebuild_but_not_complete_removal()
    {
        StoreOptions(configure);
        await Rollouts.ReleaseAsync(nameof(RolloutTally), token: Token);

        await theStore.Advanced.Clean.DeleteAllEventDataAsync(Token);
        await theStore.Advanced.Clean.DeleteAllDocumentsAsync(Token);
        await theStore.Advanced.ResetAllData(Token);

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new RolloutCounted());
            await session.SaveChangesAsync(Token);
        }

        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync<RolloutTally>(Token);
        }

        (await Rollouts.Storage.FetchAsync(Token)).Records.ShouldHaveSingleItem()
            .State.ShouldBe(nameof(ProjectionRolloutState.Building));

        await theStore.Advanced.Clean.CompletelyRemoveAllAsync(Token);
        (await theStore.Storage.Database.SchemaTables(Token)).Select(x => x.Name)
            .ShouldNotContain("mt_event_projection_rollouts");
    }

    [Fact]
    public async Task a_schema_that_was_not_migrated_yet_reads_as_held_and_refuses_a_release()
    {
        StoreOptions(configure);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using (var conn = theStore.Storage.Database.CreateConnection())
        {
            await conn.OpenAsync(Token);
            await conn.CreateCommand($"drop table {SchemaName}.mt_event_projection_rollouts").ExecuteNonQueryAsync(Token);
        }

        var store = SeparateStore(opts =>
        {
            configure(opts);
            opts.AutoCreateSchemaObjects = AutoCreate.None;
        });

        (await store.Advanced.ProjectionRollouts.AllAsync(Token)).ShouldHaveSingleItem()
            .State.ShouldBe(ProjectionRolloutState.Held);
        await Should.ThrowAsync<Npgsql.PostgresException>(() =>
            store.Advanced.ProjectionRollouts.ReleaseAsync(nameof(RolloutTally), token: Token));
    }

    [Fact]
    public async Task a_held_aggregate_can_still_be_fetched_and_written_to()
    {
        StoreOptions(configure);
        var id = Guid.NewGuid();

        await using var session = theStore.LightweightSession();
        session.Events.StartStream<RolloutTally>(id, new RolloutCounted(), new RolloutCounted());
        await session.SaveChangesAsync(Token);

        (await session.LoadAsync<RolloutTally>(id, Token)).ShouldBeNull();
        (await session.Events.FetchLatest<RolloutTally>(id, Token))!.Count.ShouldBe(2);

        var stream = await session.Events.FetchForWriting<RolloutTally>(id, Token);
        stream.Aggregate!.Count.ShouldBe(2);
        stream.AppendOne(new RolloutCounted());
        await session.SaveChangesAsync(Token);

        (await session.Events.FetchLatest<RolloutTally>(id, Token))!.Count.ShouldBe(3);
        (await session.LoadAsync<RolloutTally>(id, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task release_and_list_from_the_command_line()
    {
        StoreOptions(configure);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        (await runAsync("projections", "rollouts")).Output.ShouldContain("Held");

        var released = await runAsync("projections", "release", nameof(RolloutTally), "--version", "1");
        released.ExitCode.ShouldBe(0);
        released.Output.ShouldContain("Released RolloutTally");

        var again = await runAsync("projections", "release", nameof(RolloutTally));
        again.ExitCode.ShouldBe(0);
        again.Output.ShouldContain("nothing to release");

        (await runAsync("projections", "rollouts")).Output.ShouldContain("Building");
        (await runAsync("projections", "release", nameof(RolloutTally), "--version", "2")).ExitCode.ShouldNotBe(0);

        // The application that was already running sees it
        await Rollouts.RefreshAsync(Token);
        Rollouts.IsHeld(new ShardName(nameof(RolloutTally))).ShouldBeFalse();
    }

    // A second store that only has documents has no event tables, so there is nothing to store a limit in
    [Fact]
    public async Task the_limits_leave_a_store_without_events_out()
    {
        StoreOptions(configure);

        var set = await runAsync(addDocumentStore, "projections", "limits", "--per-server", "1");
        set.Output.ShouldContain("per database server 1");
        set.Output.ShouldNotContain("42P01");
        set.Output.ShouldNotContain("documentsonly", Case.Insensitive);
        set.ExitCode.ShouldBe(0);

        (await theStore.Advanced.ProjectionBuildSlots.FetchLimitsAsync(Token)).PerDatabaseServer.ShouldBe(1);
        (await runAsync(addDocumentStore, "projections", "limits", "--reset")).ExitCode.ShouldBe(0);

        var collection = new ServiceCollection().AddLogging();
        addDocumentStore(collection);
        await using var services = collection.BuildServiceProvider();
        Should.Throw<InvalidOperationException>(() => services.GetRequiredService<IDocumentsOnlyStore>().Advanced.ProjectionBuildSlots)
            .Message.ShouldContain("no events");
    }

    private void addDocumentStore(IServiceCollection services)
        => services.AddMartenStore<IDocumentsOnlyStore>(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = SchemaName + "_documents";

            // Which would otherwise hide that the tables are not there, by creating them
            opts.AutoCreateSchemaObjects = AutoCreate.None;
        });

    private Task<(int ExitCode, string Output)> runAsync(params string[] args) => runAsync(null, args);

    private async Task<(int ExitCode, string Output)> runAsync(Action<IServiceCollection> moreServices, params string[] args)
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer)
        });
        console.Profile.Width = 400;

        var original = AnsiConsole.Console;
        AnsiConsole.Console = console;
        try
        {
            var exitCode = await Host.CreateDefaultBuilder()
                .ConfigureServices(services =>
                {
                    services.AddMarten(opts =>
                    {
                        opts.Connection(ConnectionSource.ConnectionString);
                        opts.DatabaseSchemaName = SchemaName;
                        configure(opts);
                    });
                    moreServices?.Invoke(services);
                })
                .RunJasperFxCommands(args);

            return (exitCode, writer.ToString());
        }
        finally
        {
            AnsiConsole.Console = original;
        }
    }
}

public interface IDocumentsOnlyStore: IDocumentStore;

public record RolloutCounted;

public partial class RolloutTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(RolloutCounted _) => Count++;
}
