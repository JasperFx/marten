using System.Diagnostics;
using System.Net.Http.Json;
using Marten;
using Npgsql;

namespace RoundTripRig;

/// <summary>
///     Median latency per unit of work with latency added between the application and PostgreSQL by toxiproxy
///     (a "latency" toxic on the downstream, so every round trip pays it once). The arms of a scenario run in turns
///     within each round, and the order rotates between rounds.
/// </summary>
/// <remarks>
///     RT_TOXI_API (default http://localhost:18474) and RT_TOXI_PORT (default 25432) name toxiproxy and the
///     listening port of its proxy "rt6564", whose upstream is PostgreSQL.
/// </remarks>
public static class Timing
{
    public static async Task Run(NpgsqlConnectionStringBuilder baseConnection, string[] args)
    {
        var latencies = args[1].Split(',').Select(int.Parse).ToArray();
        var rounds = int.Parse(args[2]);
        var iterations = int.Parse(args[3]);
        var only = args.Length > 4 ? args[4] : null;

        var api = new HttpClient
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("RT_TOXI_API") ?? "http://localhost:18474")
        };
        var port = int.Parse(Environment.GetEnvironmentVariable("RT_TOXI_PORT") ?? "25432");
        var viaToxiproxy = new NpgsqlConnectionStringBuilder(baseConnection.ConnectionString)
        {
            Host = "127.0.0.1", Port = port, SslMode = SslMode.Disable, Pooling = true
        }.ConnectionString;

        var scenarios = Scenarios.All().Where(x => only == null || x.Name.Contains(only)).ToList();
        var arms = Enum.GetValues<Arm>();

        // One store per scenario and arm, built and set up once
        var cells = new List<(Scenario Scenario, Arm Arm, DocumentStore Store, object State)>();
        foreach (var scenario in scenarios)
        {
            foreach (var arm in arms)
            {
                var store = Stores.Build(viaToxiproxy, scenario.Config, arm);
                await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
                cells.Add((scenario, arm, store, await scenario.Setup(store)));
            }
        }

        var samples = new Dictionary<(int, string, Arm), List<double>>();
        var csv = new List<string> { "latency_ms,scenario,arm,round,iteration,elapsed_ms" };

        foreach (var latency in latencies)
        {
            await setLatency(api, latency);

            foreach (var cell in cells)
            {
                for (var i = 0; i < 3; i++) await cell.Scenario.Work(cell.Store, cell.State);
            }

            for (var round = 0; round < rounds; round++)
            {
                foreach (var scenario in scenarios)
                {
                    for (var a = 0; a < arms.Length; a++)
                    {
                        var arm = arms[(a + round) % arms.Length];
                        var cell = cells.Single(x => x.Scenario == scenario && x.Arm == arm);
                        var key = (latency, scenario.Name, arm);
                        if (!samples.TryGetValue(key, out var list)) samples[key] = list = new List<double>();

                        for (var i = 0; i < iterations; i++)
                        {
                            var watch = Stopwatch.StartNew();
                            await cell.Scenario.Work(cell.Store, cell.State);
                            var ms = watch.Elapsed.TotalMilliseconds;
                            list.Add(ms);
                            csv.Add($"{latency},\"{scenario.Name}\",{arm},{round},{i},{ms:0.000}");
                        }
                    }
                }

                Console.Error.WriteLine($"latency {latency} ms: round {round + 1} of {rounds} done");
            }
        }

        await setLatency(api, 0);
        foreach (var cell in cells) await cell.Store.DisposeAsync();

        var file = Environment.GetEnvironmentVariable("RT_CSV") ?? "timing.csv";
        await File.WriteAllLinesAsync(file, csv);

        foreach (var latency in latencies)
        {
            Console.WriteLine();
            Console.WriteLine($"### {latency} ms added per round trip: median ms per unit of work ({rounds} rounds x {iterations})");
            Console.WriteLine();
            Console.WriteLine("| Scenario | before | default | server | default vs before | server vs before |");
            Console.WriteLine("|---|---|---|---|---|---|");
            foreach (var scenario in scenarios)
            {
                var before = median(samples[(latency, scenario.Name, Arm.before)]);
                var standard = median(samples[(latency, scenario.Name, Arm.@default)]);
                var server = median(samples[(latency, scenario.Name, Arm.server)]);
                Console.WriteLine(
                    $"| {scenario.Name} | {before:0.00} | {standard:0.00} | {server:0.00} | {change(before, standard)} | {change(before, server)} |");
            }
        }
    }

    private static string change(double before, double after) => $"{(after - before) / before * 100:+0;-0}%";

    private static double median(List<double> values)
    {
        var sorted = values.OrderBy(x => x).ToArray();
        return sorted.Length % 2 == 1
            ? sorted[sorted.Length / 2]
            : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static async Task setLatency(HttpClient api, int latency)
    {
        await api.DeleteAsync("/proxies/rt6564/toxics/latency");
        if (latency <= 0) return;

        var response = await api.PostAsJsonAsync("/proxies/rt6564/toxics", new
        {
            name = "latency",
            type = "latency",
            stream = "downstream",
            attributes = new { latency, jitter = 0 }
        });
        response.EnsureSuccessStatusCode();
    }
}
