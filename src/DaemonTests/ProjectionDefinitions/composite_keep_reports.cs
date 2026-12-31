using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.Internals;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.ProjectionDefinitions;

public class KeepTotal
{
    public Guid Id { get; set; }
    public int Miles { get; set; }
}

public class KeepTotalProjection: SingleStreamProjection<KeepTotal, Guid>
{
    public KeepTotalProjection() => Name = "Total";
    public void Apply(DefTripMoved e, KeepTotal total) => total.Miles += e.Miles;
}

/// <summary>The same member in a later build, with another handler.</summary>
public class KeepTotalProjectionInKilometers: SingleStreamProjection<KeepTotal, Guid>
{
    public KeepTotalProjectionInKilometers() => Name = "Total";
    public void Apply(DefTripMoved e, KeepTotal total) => total.Miles += e.Miles * 8 / 5;
}

public class KeepName
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public class KeepNameProjection: SingleStreamProjection<KeepName, Guid>
{
    public KeepNameProjection() => Name = "Name";
    public void Apply(DefTripStarted e, KeepName name) => name.Name = e.Name;
}

public class KeepLabel
{
    public Guid Id { get; set; }
    public string Text { get; set; } = string.Empty;
}

/// <summary>Is given a session, so it could read what the other members write.</summary>
public class KeepLabelProjection: SingleStreamProjection<KeepLabel, Guid>
{
    public KeepLabelProjection() => Name = "Label";
    public void Apply(DefTripStarted e, KeepLabel label) => label.Text = e.Name;

    public override Task EnrichEventsAsync(SliceGroup<KeepLabel, Guid> group, IQuerySession querySession,
        CancellationToken cancellation) => Task.CompletedTask;
}

/// <summary>
/// marten#5247: which members of a composite could keep their documents under a new version of it. Only a report.
/// </summary>
public class composite_keep_reports: OneOffConfigurationsContext
{
    private const string Composite = "Trips";

    private static CancellationToken token => TestContext.Current.CancellationToken;

    private static Action<StoreOptions> theBuild(uint version, ProjectionBase total, bool label = false,
        Action<AsyncOptions>? labelReads = null, uint nameVersion = 1,
        ProjectionDefinitionTracking? tracking = ProjectionDefinitionTracking.Throw, RecordingLogger? logger = null)
        => opts =>
        {
            if (logger != null) opts.DotNetLogger = logger;
            if (tracking.HasValue) opts.Projections.TrackDefinitions(tracking.Value);

            opts.Projections.CompositeProjectionFor(Composite, composite =>
            {
                composite.Version = version;
                composite.Add((IProjectionSource<IDocumentOperations, IQuerySession>)total);
                composite.Add(new KeepNameProjection { Version = nameVersion });
                if (!label) return;

                var projection = new KeepLabelProjection();
                labelReads?.Invoke(projection.Options);
                composite.Add(projection, 2);
            });
        };

    private static async Task runAsync(DocumentStore store)
    {
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new DefTripStarted("One"), new DefTripMoved(5));
            await session.SaveChangesAsync(token);
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();
    }

    private static CompositeMemberKeepReport member(CompositeKeepReport report, string name)
        => report.Members.Single(x => x.Name == name);

    [Fact]
    public async Task compared_with_what_the_database_recorded()
    {
        await runAsync(StoreOptions(theBuild(1, new KeepTotalProjection())));
        var next = SeparateStore(theBuild(2, new KeepTotalProjection { IncludeArchivedEvents = true }));

        var report = (await next.Advanced.FetchCompositeKeepReportsAsync(token)).Single();

        report.Database.ShouldBe(next.Tenancy.Default.Database.Identifier);
        report.FromVersion.ShouldBe(1u);
        report.ToVersion.ShouldBe(2u);
        report.KeepsDocuments.ShouldBeFalse();
        report.Describe().ShouldContain(CompositeKeepReport.NothingIsKept);
        member(report, "Name").CouldKeep.ShouldBeTrue();
        member(report, "Total").Reasons.Select(x => x.Kind).ShouldContain(CompositeKeepReasonKind.Changed);

        // It recorded nothing for the new version
        (await next.Advanced.FetchProjectionDefinitionsAsync(token)).Select(x => x.Version).ShouldBe([1u]);
    }

    [Fact]
    public async Task a_member_that_says_nothing_about_its_reads_and_one_that_does()
    {
        await runAsync(StoreOptions(theBuild(1, new KeepTotalProjection(), label: true)));

        var silent = SeparateStore(theBuild(2, new KeepTotalProjectionInKilometers(), label: true));
        var report = (await silent.Advanced.FetchCompositeKeepReportsAsync(token)).Single();
        report.CouldKeep.ShouldBe(0);
        report.CouldKeepOnceDeclared.ShouldBe(2);

        var declared = SeparateStore(theBuild(2, new KeepTotalProjectionInKilometers(), label: true,
            labelReads: x => x.ReadsDocumentsOf<KeepTotal>()));
        report = (await declared.Advanced.FetchCompositeKeepReportsAsync(token)).Single();
        member(report, "Label").Reasons.Single().Text.ShouldBe("reads Total");
        member(report, "Name").CouldKeep.ShouldBeTrue();
    }

    // Marten gives every member the version of the composite, so the member's own is recorded apart
    [Fact]
    public async Task a_member_with_a_new_version_of_its_own()
    {
        await runAsync(StoreOptions(theBuild(1, new KeepTotalProjection())));

        var next = SeparateStore(theBuild(2, new KeepTotalProjection(), nameVersion: 2));
        var report = (await next.Advanced.FetchCompositeKeepReportsAsync(token)).Single();

        member(report, "Name").Reasons.Single().Text.ShouldBe("has a new version of its own: 1 -> 2");
        member(report, "Total").CouldKeep.ShouldBeTrue();
    }

    [Fact]
    public async Task a_database_that_recorded_nothing_is_left_as_it_is()
    {
        var store = StoreOptions(theBuild(1, new KeepTotalProjection()));

        (await store.Advanced.FetchCompositeKeepReportsAsync(token)).ShouldBeEmpty();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(token);
        await using var command = new NpgsqlCommand("select count(*) from information_schema.tables where table_schema = :schema", conn);
        command.Parameters.AddWithValue("schema", store.Options.Events.DatabaseSchemaName);
        (await command.ExecuteScalarAsync(token)).ShouldBe(0L);
    }

    [Fact]
    public async Task a_store_that_does_not_track_definitions_says_so()
    {
        var store = StoreOptions(theBuild(1, new KeepTotalProjection(), tracking: null));

        (await Should.ThrowAsync<NotSupportedException>(() => store.Advanced.FetchCompositeKeepReportsAsync(token)))
            .Message.ShouldContain("TrackDefinitions");
    }

    [Fact]
    public void documents_that_are_not_in_tables_of_marten()
    {
        var before = ((IEventStore)StoreOptions(theBuild(1, new KeepTotalProjection()))).ProjectionDefinitions();
        var next = SeparateStore(opts =>
        {
            theBuild(2, new KeepTotalProjection())(opts);

            // As the registration of an EF Core projection does it
            opts.CustomProjectionStorageProviders[typeof(KeepTotal)] = (_, _) => throw new NotSupportedException();
        });

        var report = next.Advanced.CompositeKeepReports(before).Single();
        member(report, "Total").Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.NotSupportedByStore);
        member(report, "Name").CouldKeep.ShouldBeTrue();
    }

    // Under Throw, a definition that counted as changed would stop the composite
    [Fact]
    public async Task a_definition_recorded_by_an_earlier_version_of_marten_has_not_changed()
    {
        var logger = new RecordingLogger();
        var store = StoreOptions(theBuild(1, new KeepTotalProjection(), logger: logger));
        var running = ((IEventStore)store).ProjectionDefinitions().Single();
        var recorded = withoutTheAdditions(running);
        recorded.ShouldNotBe(running);

        var database = (MartenDatabase)store.Tenancy.Default.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent), token);
        (await database.TryInsertProjectionDefinitionAsync(new StoredProjectionDefinition(recorded, recorded),
            "an earlier build", token)).ShouldBeTrue();
        var before = (await store.Advanced.FetchProjectionDefinitionsAsync(token)).Single();

        await runAsync(store);

        var after = (await store.Advanced.FetchProjectionDefinitionsAsync(token)).Single();
        after.Stored.Current.ShouldBe(running);
        after.Stored.Clean.ShouldBe(running);
        after.IsMixed.ShouldBeFalse();
        // For a node of the earlier version that still runs
        after.Stored.History.ShouldBe([recorded]);
        after.ChangedAt.ShouldBe(before.ChangedAt);
        after.CleanAt.ShouldBe(before.CleanAt);
        after.RegisteredBy.ShouldBe("an earlier build");
        logger.Entries.Where(x => x.Level >= LogLevel.Warning && x.Message.Contains("definition")).ShouldBeEmpty();

        static ProjectionDefinition withoutTheAdditions(ProjectionDefinition x)
            => new(x.Name, x.Version, x.Scheme, x.Code, x.CodeNotes,
                x.Components.Where(p => p.Key != DefinitionKeys.EventTypeFilter && p.Key != DefinitionKeys.MemberVersion),
                x.Members.Select(withoutTheAdditions));
    }

    // The command, for an application whose database can't be reached
    [Fact]
    public async Task from_the_command_line_with_a_lock_file()
    {
        var lockFile = Path.Combine(AppContext.BaseDirectory, $"keep-{Guid.NewGuid():N}.lock.json");
        var json = Path.ChangeExtension(lockFile, ".report.json");
        try
        {
            (await new ProjectionsCommand().Execute(new ProjectionInput
            {
                HostBuilder = anUnreachableHost(theBuild(1, new KeepTotalProjection())),
                Action = ProjectionAction.definitions,
                WriteFlag = lockFile
            })).ShouldBeTrue();

            (await new ProjectionsCommand().Execute(new ProjectionInput
            {
                HostBuilder = anUnreachableHost(theBuild(2, new KeepTotalProjectionInKilometers())),
                Action = ProjectionAction.definitions,
                KeepReportFlag = true,
                AgainstFlag = lockFile,
                JsonFlag = json
            })).ShouldBeTrue();

            var report = await File.ReadAllTextAsync(json, token);
            report.ShouldContain("\"couldKeep\": 1");
            report.ShouldContain(CompositeKeepReport.NothingIsKept);
        }
        finally
        {
            File.Delete(lockFile);
            File.Delete(json);
        }
    }

    private static IHostBuilder anUnreachableHost(Action<StoreOptions> configure)
        => Host.CreateDefaultBuilder().ConfigureServices(services => services.AddMarten(opts =>
        {
            opts.Connection(new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
            {
                Host = "127.0.0.1", Port = 1, Timeout = 1
            }.ConnectionString);
            configure(opts);
        }));
}
