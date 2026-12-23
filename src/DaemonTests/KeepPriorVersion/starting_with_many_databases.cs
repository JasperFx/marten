using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: a process that starts, or that only reads, does the same small amount of work for any number of
///     databases. PostgreSQL itself counts what reaches each of them.
/// </summary>
public class starting_with_many_databases: IAsyncLifetime
{
    private const string Prefix = "kept_many_";

    // 512 of them takes a minute, so that is for who wants to measure it
    private static readonly int Many = int.Parse(Environment.GetEnvironmentVariable("KEPT_DATABASES") ?? "16");

    private readonly ITestOutputHelper _output;

    public starting_with_many_databases(ITestOutputHelper output) => _output = output;

    public async ValueTask InitializeAsync() => await dropDatabases();

    public async ValueTask DisposeAsync() => await dropDatabases();

    private static async Task dropDatabases()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        foreach (var name in await names(conn))
        {
            await conn.CreateCommand($"drop database if exists {name} with (force)").ExecuteNonQueryAsync();
        }
    }

    private static async Task<string[]> names(NpgsqlConnection conn)
    {
        var found = new List<string>();
        await using var reader = await conn.CreateCommand($"select datname from pg_database where datname like '{Prefix}%'").ExecuteReaderAsync();
        while (await reader.ReadAsync()) found.Add(reader.GetString(0));
        return found.ToArray();
    }

    private static string connectionTo(int database) =>
        new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Database = $"{Prefix}{database}" }.ConnectionString;

    private static DocumentStore node(int databases, uint version = 2) => DocumentStore.For(opts =>
    {
        opts.DisableNpgsqlLogging = true;
        opts.MultiTenantedDatabases(x =>
        {
            for (var i = 1; i <= databases; i++) x.AddSingleTenantDatabase(connectionTo(i), $"tenant{i}");
        });
        var projection = new TallyProjection($"release {version}") { Version = version };
        opts.Projections.Add(version == 1 ? projection : projection.Keeping(1), ProjectionLifecycle.Async);
    });

    private static async Task read(DocumentStore store)
    {
        await using var session = await store.LightweightSerializableSessionAsync(new Marten.Services.SessionOptions { TenantId = "tenant1" });
        (await session.LoadAsync<Tally>(Guid.NewGuid())).ShouldBeNull();
    }

    // Which databases anything connected to, and how many transactions there were in all of them
    private static async Task<(int Databases, long Connections, long Transactions)> counted(Func<Task> action)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();

        var before = await stats(conn);
        await action();

        // A backend reports what it did once in a while, and when it ends
        await Task.Delay(1500);
        NpgsqlConnection.ClearAllPools();
        await Task.Delay(1000);

        var after = await stats(conn);
        var changes = after.Select(x => (Connections: x.Value.Item1 - before[x.Key].Item1, Transactions: x.Value.Item2 - before[x.Key].Item2)).ToArray();
        return (changes.Count(x => x.Connections > 0), changes.Sum(x => x.Connections), changes.Sum(x => x.Transactions));
    }

    private static async Task<Dictionary<string, (long, long)>> stats(NpgsqlConnection conn)
    {
        var found = new Dictionary<string, (long, long)>();
        await using var reader = await conn.CreateCommand(
            $"select datname, sessions, xact_commit + xact_rollback from pg_stat_database where datname like '{Prefix}%'").ExecuteReaderAsync();
        while (await reader.ReadAsync()) found[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
        return found;
    }

    [Fact]
    public async Task the_number_of_databases_makes_no_difference()
    {
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            for (var i = 1; i <= Many; i++) await conn.CreateCommand($"create database {Prefix}{i} strategy wal_log").ExecuteNonQueryAsync();
        }

        // Release 1 has a table in every database, so also in the one that is asked first
        await using (var store = node(Many, 1))
        {
            var databases = await store.Storage.AllDatabases();
            await databases[0].EnsureStorageExistsAsync(typeof(Tally));
        }

        // The very first process, which has nothing to go by and looks into a few of them
        var first = await counted(async () =>
        {
            await using var store = node(Many);
            await read(store);
        });
        _output.WriteLine($"{Many} databases, first process: {first}");
        first.Databases.ShouldBeLessThanOrEqualTo(9);

        var transactions = new List<(long Start, long Running)>();

        foreach (var databases in new[] { 1, Many })
        {
            var start = await counted(async () =>
            {
                await using var store = node(databases);
                await read(store);
            });
            _output.WriteLine($"{databases} databases, start: {start}");

            // The home of the state, the one with the table of version 1, and the one that is read from
            start.Databases.ShouldBeLessThanOrEqualTo(3);

            var running = await counted(async () =>
            {
                await using var store = node(databases);
                await read(store);
                await Task.Delay(12.Seconds());
            });
            _output.WriteLine($"{databases} databases, start and 12 seconds of reading: {running}");
            running.Databases.ShouldBe(start.Databases);
            transactions.Add((start.Transactions, running.Transactions));
        }

        // A round of the loop more or less
        Math.Abs(transactions[0].Start - transactions[1].Start).ShouldBeLessThanOrEqualTo(10);
        Math.Abs(transactions[0].Running - transactions[1].Running).ShouldBeLessThanOrEqualTo(20);
    }
}
