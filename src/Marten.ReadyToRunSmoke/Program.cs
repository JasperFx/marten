// #6246: ReadyToRun smoke for runtime-async. See the csproj header. Run by `./build.sh test-ready-to-run` after
// `dotnet publish -f net11.0 -p:PublishReadyToRun=true`, with the expect-ready-to-run argument.
using System.Reflection;
using System.Reflection.PortableExecutable;
using JasperFx;
using JasperFx.Events.Projections;
using Marten;
using Marten.AspNetCore;
using Marten.EntityFrameworkCore;
using Marten.Events.Aggregation;
using Marten.Newtonsoft;
using Marten.NodaTimePlugin;
using Marten.ReadyToRunSmoke;

var expectReadyToRun = args.Contains("expect-ready-to-run");
var failures = new List<string>();

var connection = Environment.GetEnvironmentVariable("marten_testing_database")
                 ?? "Host=localhost;Port=5432;Database=marten_testing;Username=postgres;password=postgres";

try
{
    await using var store = DocumentStore.For(opts =>
    {
        opts.Connection(connection);
        opts.DatabaseSchemaName = "ready_to_run_smoke";
        opts.AutoCreateSchemaObjects = AutoCreate.All;
        opts.Projections.Add<TallyProjection>(ProjectionLifecycle.Inline);
    });

    await store.Advanced.Clean.CompletelyRemoveAllAsync();

    // Documents: a write, a load, LINQ
    var docId = Guid.NewGuid();
    await using (var session = store.LightweightSession())
    {
        session.Store(new Widget { Id = docId, Name = "ready-to-run", Size = 3 });
        session.Store(new Widget { Id = Guid.NewGuid(), Name = "other", Size = 7 });
        await session.SaveChangesAsync();
    }

    await using (var query = store.QuerySession())
    {
        var loaded = await query.LoadAsync<Widget>(docId);
        if (loaded?.Name != "ready-to-run") failures.Add($"LoadAsync returned '{loaded?.Name}'");

        var big = await query.Query<Widget>().Where(x => x.Size > 5).ToListAsync();
        if (big.Count != 1 || big[0].Name != "other")
        {
            failures.Add($"LINQ returned [{string.Join(", ", big.Select(x => x.Name))}]");
        }

        var total = await query.Query<Widget>().SumAsync(x => x.Size);
        if (total != 10) failures.Add($"SumAsync returned {total}");
    }

    // Events: an append with an inline projection, a fetch and a live aggregation
    var streamId = Guid.NewGuid();
    await using (var session = store.LightweightSession())
    {
        session.Events.StartStream<Tally>(streamId, new Counted(2), new Counted(5));
        await session.SaveChangesAsync();
    }

    await using (var query = store.QuerySession())
    {
        var events = await query.Events.FetchStreamAsync(streamId);
        if (events.Count != 2) failures.Add($"FetchStreamAsync returned {events.Count} events");

        var inline = await query.LoadAsync<Tally>(streamId);
        if (inline?.Total != 7) failures.Add($"the inline projection wrote {inline?.Total}");

        var live = await query.Events.AggregateStreamAsync<Tally>(streamId);
        if (live?.Total != 7) failures.Add($"AggregateStreamAsync returned {live?.Total}");
    }

    await store.Advanced.Clean.CompletelyRemoveAllAsync();
}
catch (Exception e)
{
    failures.Add(e.ToString());
}

if (expectReadyToRun)
{
    foreach (var assembly in new[]
             {
                 typeof(DocumentStore).Assembly, typeof(Marten.AspNetCore.QueryableExtensions).Assembly,
                 typeof(EfCoreProjectionExtensions).Assembly, typeof(MartenNewtonsoftExtensions).Assembly,
                 typeof(InstantJsonConverter).Assembly
             })
    {
        var name = assembly.GetName().Name;
        using var pe = new PEReader(File.OpenRead(assembly.Location));
        var readyToRun = pe.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory.Size > 0;
        if (!readyToRun) failures.Add($"{name} is not a ReadyToRun image");

        // MethodImplAttributes.Async (0x2000) marks a runtime-async method
        var runtimeAsync = assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
                                          BindingFlags.Public | BindingFlags.NonPublic))
            .Count(m => ((int)m.MethodImplementationFlags & 0x2000) != 0);

        Console.WriteLine($"{name}: ReadyToRun={readyToRun}, runtime-async methods={runtimeAsync}");

#if MARTEN_RUNTIME_ASYNC
        if (name == "Marten" && runtimeAsync == 0) failures.Add($"{name} has no runtime-async methods");
#endif
    }
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("ReadyToRun smoke FAILED:");
    foreach (var failure in failures) Console.Error.WriteLine("  " + failure);
    return 1;
}

Console.WriteLine("ReadyToRun smoke passed");
return 0;

namespace Marten.ReadyToRunSmoke
{
    public class Widget
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public int Size { get; set; }
    }

    public record Counted(int Amount);

    public class Tally
    {
        public Guid Id { get; set; }
        public int Total { get; set; }
    }

    public partial class TallyProjection : SingleStreamProjection<Tally, Guid>
    {
        public Tally Create(Counted counted) => new() { Total = counted.Amount };

        public void Apply(Counted counted, Tally tally) => tally.Total += counted.Amount;
    }
}
