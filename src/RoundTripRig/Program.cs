using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Npgsql;
using RoundTripRig;

// marten#6564.
//   count [filter]                          round trips per unit of work, per arm, with the SQL of each trip
//   time <ms,ms,..> <rounds> <iters> [filter] median latency per unit of work through toxiproxy, arms in turns
//   daemon                                  the async daemon's round trips
// Arms: before = CommitInWriteBatch off (Marten before 10.8), default = 10.8's default, server =
// DecideConcurrencyChecksOnServer on.
var command = args.Length > 0 ? args[0] : "count";

var baseConnection = new NpgsqlConnectionStringBuilder(
    Environment.GetEnvironmentVariable("marten_testing_database")
    ?? "Host=localhost;Port=5432;Database=rt6564;Username=postgres;password=postgres");

await Db.EnsureDatabase(baseConnection);

await using var proxy = new CountingProxy(baseConnection.Host!, baseConnection.Port);
var viaProxy = new NpgsqlConnectionStringBuilder(baseConnection.ConnectionString)
{
    Host = "127.0.0.1", Port = proxy.Port, SslMode = SslMode.Disable, Pooling = true
}.ConnectionString;

switch (command)
{
    case "count":
    {
        var only = args.Length > 1 ? args[1] : null;
        var showSql = Environment.GetEnvironmentVariable("RT_SQL") == "1";
        Console.WriteLine("| Scenario | before | default | server |");
        Console.WriteLine("|---|---|---|---|");
        foreach (var scenario in Scenarios.All().Where(x => only == null || x.Name.Contains(only)))
        {
            var cells = new List<string>();
            var traces = new List<string>();
            foreach (var arm in Enum.GetValues<Arm>())
            {
                await using var store = Stores.Build(viaProxy, scenario.Config, arm);
                await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
                try
                {
                    var state = await scenario.Setup(store);
                    for (var i = 0; i < 3; i++) await scenario.Work(store, state);

                    var perIteration = new List<int>();
                    List<CountingProxy.Flight> last = new();
                    for (var i = 0; i < 7; i++)
                    {
                        proxy.Start();
                        await scenario.Work(store, state);
                        last = proxy.Stop();
                        perIteration.Add(last.Count);
                    }

                    perIteration.Sort();
                    cells.Add(perIteration[perIteration.Count / 2].ToString());
                    if (showSql)
                    {
                        traces.Add($"   {arm}:");
                        traces.AddRange(last.Select(f =>
                            $"     [{f.Statements.Count} stmt] {string.Join(" | ", f.Statements.Select(x => x.Length > 50 ? x[..50] : x).Take(4))}"));
                    }
                }
                catch (Exception e)
                {
                    proxy.Stop();
                    cells.Add("FAILED " + e.GetType().Name);
                }
            }

            Console.WriteLine($"| {scenario.Name} | {string.Join(" | ", cells)} |");
            foreach (var line in traces) Console.WriteLine(line);
        }

        break;
    }

    case "time":
        await Timing.Run(baseConnection, args);
        break;

    case "daemon":
        await Daemon.Count(viaProxy, proxy);
        break;

    default:
        Console.WriteLine("usage: RoundTripRig count [filter] | time <ms,ms> <rounds> <iterations> [filter] | daemon");
        break;
}

await Db.DropSchemas(baseConnection);

// ---------------------------------------------------------------------------------------------------------------

public record Doc(Guid Id, string Name);

public class OptimisticDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public class RevisionedDoc : IRevisioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int Version { get; set; }
}

public record Started(string Name);
public record Moved(int Distance);
public record Snapped(int Distance);

public class LiveTrip
{
    public Guid Id { get; set; }
    public int Distance { get; set; }
    public void Apply(Started _) { }
    public void Apply(Moved e) => Distance += e.Distance;
}

public class SnapTrip
{
    public Guid Id { get; set; }
    public int Distance { get; set; }
    public void Apply(Snapped e) => Distance += e.Distance;
}

public class DaemonTrip
{
    public Guid Id { get; set; }
    public int Distance { get; set; }
    public void Apply(Moved e) => Distance += e.Distance;
}

public record CourseId(Guid Value);
public record CourseOpened(Guid CourseId, int Capacity);
public record Enrolled(Guid CourseId, Guid StudentId);

[BoundaryAggregate]
public class CourseState
{
    public int Capacity { get; set; }
    public int Enrolled { get; set; }
    public void Apply(CourseOpened e) => Capacity = e.Capacity;
    public void Apply(Enrolled _) => Enrolled++;
}

public record StoreConfig(string Schema, EventAppendMode Mode = EventAppendMode.Quick, bool Daemon = false);

public enum Arm
{
    before,
    @default,
    server
}

public record Scenario(string Name, StoreConfig Config, Func<IDocumentStore, Task<object>> Setup,
    Func<IDocumentStore, object, Task> Work);

public static class Stores
{
    public static DocumentStore Build(string connectionString, StoreConfig config, Arm arm = Arm.@default)
    {
        return DocumentStore.For(opts =>
        {
            opts.Advanced.CommitInWriteBatch = arm != Arm.before;
            opts.Advanced.DecideConcurrencyChecksOnServer = arm == Arm.server;
            opts.DisableNpgsqlLogging = true;
            opts.Connection(connectionString);
            opts.DatabaseSchemaName = config.Schema;
            opts.Events.DatabaseSchemaName = config.Schema;
            opts.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            opts.Events.AppendMode = config.Mode;

            opts.Schema.For<OptimisticDoc>().UseOptimisticConcurrency(true);
            opts.Schema.For<RevisionedDoc>().UseNumericRevisions(true);

            opts.Projections.Snapshot<SnapTrip>(SnapshotLifecycle.Inline);
            if (config.Daemon) opts.Projections.Snapshot<DaemonTrip>(SnapshotLifecycle.Async);

            opts.Events.AddEventType<CourseOpened>();
            opts.Events.AddEventType<Enrolled>();
            opts.Events.RegisterTagType<CourseId>("course");
        });
    }
}

public static class Scenarios
{
    private static Task<object> nothing(IDocumentStore _) => Task.FromResult<object>(new object());

    private static async Task<object> aStream(IDocumentStore store, object first)
    {
        var id = Guid.NewGuid();
        await using var session = store.LightweightSession();
        session.Events.StartStream(id, first);
        await session.SaveChangesAsync();
        return id;
    }

    public static IEnumerable<Scenario> All()
    {
        var docs = new StoreConfig("rt_docs");

        yield return new Scenario("store one document", docs, nothing, async (store, _) =>
        {
            await using var session = store.LightweightSession();
            session.Store(new Doc(Guid.NewGuid(), "one"));
            await session.SaveChangesAsync();
        });

        yield return new Scenario("store 100 documents", docs, nothing, async (store, _) =>
        {
            await using var session = store.LightweightSession();
            for (var i = 0; i < 100; i++) session.Store(new Doc(Guid.NewGuid(), "many"));
            await session.SaveChangesAsync();
        });

        yield return new Scenario("store 600 documents (2 pages)", docs, nothing, async (store, _) =>
        {
            await using var session = store.LightweightSession();
            for (var i = 0; i < 600; i++) session.Store(new Doc(Guid.NewGuid(), "pages"));
            await session.SaveChangesAsync();
        });

        yield return new Scenario("insert one document", docs, nothing, async (store, _) =>
        {
            await using var session = store.LightweightSession();
            session.Insert(new Doc(Guid.NewGuid(), "one"));
            await session.SaveChangesAsync();
        });

        yield return new Scenario("update one document", docs, async store =>
        {
            var doc = new Doc(Guid.NewGuid(), "one");
            await using var session = store.LightweightSession();
            session.Store(doc);
            await session.SaveChangesAsync();
            return doc;
        }, async (store, state) =>
        {
            await using var session = store.LightweightSession();
            session.Update((Doc)state);
            await session.SaveChangesAsync();
        });

        yield return new Scenario("load + store, optimistic concurrency", docs, async store =>
        {
            var doc = new OptimisticDoc { Id = Guid.NewGuid() };
            await using var session = store.LightweightSession();
            session.Store(doc);
            await session.SaveChangesAsync();
            return doc.Id;
        }, async (store, state) =>
        {
            await using var session = store.LightweightSession();
            var doc = await session.LoadAsync<OptimisticDoc>((Guid)state);
            doc!.Name += "x";
            session.Store(doc);
            await session.SaveChangesAsync();
        });

        yield return new Scenario("load + store, numeric revisions", docs, async store =>
        {
            var doc = new RevisionedDoc { Id = Guid.NewGuid() };
            await using var session = store.LightweightSession();
            session.Store(doc);
            await session.SaveChangesAsync();
            return doc.Id;
        }, async (store, state) =>
        {
            await using var session = store.LightweightSession();
            var doc = await session.LoadAsync<RevisionedDoc>((Guid)state);
            doc!.Name += "x";
            session.UpdateRevision(doc, doc.Version + 1);
            await session.SaveChangesAsync();
        });

        foreach (var mode in new[] { EventAppendMode.Quick, EventAppendMode.QuickWithServerTimestamps, EventAppendMode.Rich })
        {
            var config = new StoreConfig("rt_" + mode.ToString().ToLowerInvariant(), mode);
            var m = mode.ToString();

            yield return new Scenario($"{m}: start a stream with 3 events", config, nothing, async (store, _) =>
            {
                await using var session = store.LightweightSession();
                session.Events.StartStream(Guid.NewGuid(), new Started("a"), new Moved(1), new Moved(2));
                await session.SaveChangesAsync();
            });

            yield return new Scenario($"{m}: append 1 event", config, s => aStream(s, new Started("a")),
                async (store, state) =>
                {
                    await using var session = store.LightweightSession();
                    session.Events.Append((Guid)state, new Moved(1));
                    await session.SaveChangesAsync();
                });

            yield return new Scenario($"{m}: FetchForWriting + append 1 event", config,
                s => aStream(s, new Started("a")), async (store, state) =>
                {
                    await using var session = store.LightweightSession();
                    var stream = await session.Events.FetchForWriting<LiveTrip>((Guid)state);
                    stream.AppendOne(new Moved(1));
                    await session.SaveChangesAsync();
                });

            yield return new Scenario($"{m}: FetchForWriting + append, inline snapshot", config,
                s => aStream(s, new Snapped(0)), async (store, state) =>
                {
                    await using var session = store.LightweightSession();
                    var stream = await session.Events.FetchForWriting<SnapTrip>((Guid)state);
                    stream.AppendOne(new Snapped(1));
                    await session.SaveChangesAsync();
                });

            yield return new Scenario($"{m}: 100 events to 10 streams, inline snapshot", config, nothing,
                async (store, _) =>
                {
                    await using var session = store.LightweightSession();
                    for (var i = 0; i < 10; i++)
                    {
                        session.Events.StartStream(Guid.NewGuid(),
                            Enumerable.Range(0, 10).Select(x => (object)new Snapped(x)).ToArray());
                    }

                    await session.SaveChangesAsync();
                });

            yield return new Scenario($"{m}: mixed: document, optimistic document, append with expected version",
                config, async store =>
                {
                    var doc = new OptimisticDoc { Id = Guid.NewGuid() };
                    await using var session = store.LightweightSession();
                    session.Store(doc);
                    var id = Guid.NewGuid();
                    session.Events.StartStream(id, new Started("a"));
                    await session.SaveChangesAsync();
                    return (doc.Id, id);
                }, async (store, state) =>
                {
                    var (docId, streamId) = ((Guid, Guid))state;
                    await using var session = store.LightweightSession();
                    var doc = await session.LoadAsync<OptimisticDoc>(docId);
                    var stream = await session.Events.FetchStreamStateAsync(streamId);
                    session.Store(doc!);
                    session.Store(new Doc(Guid.NewGuid(), "mixed"));
                    session.Events.Append(streamId, stream!.Version + 1, new Moved(1));
                    await session.SaveChangesAsync();
                });

            yield return new Scenario($"{m}: DCB boundary, FetchForWritingByTags + append", config, async store =>
            {
                var course = Guid.NewGuid();
                await using var session = store.LightweightSession();
                var opened = session.Events.BuildEvent(new CourseOpened(course, 1_000_000));
                opened.WithTag(new CourseId(course));
                session.Events.StartStream(Guid.NewGuid(), opened);
                await session.SaveChangesAsync();
                return course;
            }, async (store, state) =>
            {
                var course = (Guid)state;
                await using var session = store.LightweightSession();
                var query = new EventTagQuery().Or(new CourseId(course)).AndEventsOfType<CourseOpened, Enrolled>();
                var boundary = await session.Events.FetchForWritingByTags<CourseState>(query);
                var enrolled = session.Events.BuildEvent(new Enrolled(course, Guid.NewGuid()));
                enrolled.WithTag(new CourseId(course));
                boundary.AppendOne(enrolled);
                await session.SaveChangesAsync();
            });
        }
    }
}

public static class Daemon
{
    /// <summary>
    ///     Appends 1,000 events to 100 streams, runs the async daemon over them and lists every round trip that
    ///     wrote the projection's documents or committed.
    /// </summary>
    public static async Task Count(string connectionString, CountingProxy proxy)
    {
        await using var store = Stores.Build(connectionString, new StoreConfig("rt_daemon", Daemon: true));
        await store.Advanced.Clean.CompletelyRemoveAllAsync();
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using (var session = store.LightweightSession())
        {
            for (var i = 0; i < 100; i++)
            {
                session.Events.StartStream(Guid.NewGuid(), Enumerable.Range(0, 10).Select(x => (object)new Moved(x)).ToArray());
            }

            await session.SaveChangesAsync();
        }

        proxy.Start();
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await store.WaitForNonStaleProjectionDataAsync(TimeSpan.FromSeconds(30));
        await daemon.StopAllAsync();
        var flights = proxy.Stop();

        Console.WriteLine($"## async daemon, 1,000 events, 100 streams: {flights.Count} round trips in all");
        foreach (var flight in flights)
        {
            var writes = flight.Statements.Any(s => s.Contains("daemontrip", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("select", StringComparison.OrdinalIgnoreCase));
            var commits = flight.Statements.Any(s => s.Equals("commit", StringComparison.OrdinalIgnoreCase) || s.StartsWith("COMMIT"));
            var begins = flight.Statements.Any(s => s.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase));
            if (!writes && !commits && !begins) continue;

            var shown = flight.Statements.Select(s => s.Length > 50 ? s[..50] : s).Take(5);
            Console.WriteLine($"   conn {flight.Connection} [{flight.Statements.Count} stmt] {string.Join(" | ", shown)}");
        }
    }
}

public static class Db
{
    public static async Task EnsureDatabase(NpgsqlConnectionStringBuilder builder)
    {
        var admin = new NpgsqlConnectionStringBuilder(builder.ConnectionString) { Database = "postgres", Pooling = false };
        await using var conn = new NpgsqlConnection(admin.ConnectionString);
        await conn.OpenAsync();
        await using var check = new NpgsqlCommand("select 1 from pg_database where datname = @n", conn);
        check.Parameters.AddWithValue("n", builder.Database!);
        if (await check.ExecuteScalarAsync() == null)
        {
            await using var create = new NpgsqlCommand($"create database \"{builder.Database}\"", conn);
            await create.ExecuteNonQueryAsync();
        }

        await using var db = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(builder.ConnectionString) { Pooling = false }.ConnectionString);
        await db.OpenAsync();
        await using var ext = new NpgsqlCommand("create extension if not exists hstore", db);
        await ext.ExecuteNonQueryAsync();
    }

    public static async Task DropSchemas(NpgsqlConnectionStringBuilder builder)
    {
        await using var db = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(builder.ConnectionString) { Pooling = false }.ConnectionString);
        await db.OpenAsync();
        await using var drop = new NpgsqlCommand(
            "do $$ declare s text; begin for s in select nspname from pg_namespace where nspname like 'rt\\_%' loop execute 'drop schema ' || s || ' cascade'; end loop; end $$",
            db);
        await drop.ExecuteNonQueryAsync();
    }
}
