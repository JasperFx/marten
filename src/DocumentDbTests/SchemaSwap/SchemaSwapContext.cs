using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Linq;
using Marten.Testing.Harness;
using Npgsql;
using Weasel.Core;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

public class SwapDoc
{
    public Guid Id { get; set; }
    public string Source { get; set; }
    public string Name { get; set; }
    public int Number { get; set; }
    public DateTimeOffset When { get; set; } = DateTimeOffset.UtcNow;
}

public class SwapDocById: ICompiledQuery<SwapDoc, SwapDoc>
{
    public Guid Id { get; set; }

    public Expression<Func<IMartenQueryable<SwapDoc>, SwapDoc>> QueryIs()
        => q => q.FirstOrDefault(x => x.Id == Id);
}

/// <summary>
///     Marten#6519 verification. A rebuild that builds a projected document in a "shadow" schema and then swaps
///     tables needs PostgreSQL and Marten to behave in particular ways while and after
///     <c>ALTER TABLE ... SET SCHEMA</c> runs. The facts in this folder state how they do behave, with the swap done in
///     plain SQL: nothing here is a Marten feature.
/// </summary>
/// <remarks>
///     Three schemas per test class: the live one is the store's own schema, <see cref="Shadow" /> holds the copy and
///     <see cref="Retired" /> takes the table that was swapped out.
/// </remarks>
public abstract class SchemaSwapContext: OneOffConfigurationsContext
{
    protected const string DocTable = "mt_doc_swapdoc";

    // One name for every test, because a publication FOR ALL TABLES that a killed run left here would refuse every switch
    protected const string Publication = "schema_swap_pub";

    protected string Live => _schemaName;
    protected string Shadow => _schemaName + "_shadow";
    protected string Retired => _schemaName + "_retired";

    public override async ValueTask InitializeAsync()
    {
        // A few at a time: dropping a schema locks every table and index in it, and a test can leave thousands
        while (await ListAsync(
                   $"select c.oid::regclass::text from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relispartition and c.relkind = 'r' and n.nspname in ('{Live}', '{Shadow}', '{Retired}') limit 200")
               is { Count: > 0 } partitions)
        {
            await ExecuteAsync($"drop table {string.Join(", ", partitions)} cascade");
        }

        await ExecuteAsync(
            $"drop publication if exists {Publication}; drop schema if exists {Live} cascade; drop schema if exists {Shadow} cascade; drop schema if exists {Retired} cascade; create schema {Retired};");
    }

    /// <summary>
    ///     A store whose documents live in <paramref name="tableSchema" /> while everything else (system functions, the
    ///     event store, documents referenced by foreign keys) stays in the live schema. This is how the copy is built.
    /// </summary>
    protected DocumentStore StoreWithDocumentsIn(string tableSchema, Action<StoreOptions> configure = null) =>
        SeparateStore(opts =>
        {
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Schema.For<SwapDoc>().DatabaseSchemaName(tableSchema);
            configure?.Invoke(opts);
        });

    /// <summary>
    ///     One store on the live table and one on the copy, both tables created, each holding the same document with a
    ///     <see cref="SwapDoc.Source" /> that says which table it was read from.
    /// </summary>
    protected async Task<Guid> BuildLiveAndShadowAsync(Action<StoreOptions> configure = null)
    {
        var id = Guid.NewGuid();

        foreach (var (schema, source) in new[] { (Live, "live"), (Shadow, "shadow") })
        {
            var store = StoreWithDocumentsIn(schema, configure);
            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

            await using var session = store.LightweightSession();
            session.Store(new SwapDoc { Id = id, Source = source, Name = "Swap", Number = 1 });
            await session.SaveChangesAsync();
        }

        return id;
    }

    /// <summary>
    ///     A store on a pool of ONE connection with Npgsql's automatic preparation on, so what a session prepared before
    ///     the swap is what a session uses after it. <c>AutoCreate.None</c>: it never looks at the schema.
    /// </summary>
    protected DocumentStore SingleConnectionStore(Action<StoreOptions> configure = null) =>
        SeparateStore(opts =>
        {
            opts.Connection(SingleConnection(autoPrepare: true));
            opts.AutoCreateSchemaObjects = AutoCreate.None;
            opts.Schema.For<SwapDoc>().DatabaseSchemaName(Live);
            configure?.Invoke(opts);
        });

    protected static string SingleConnection(bool autoPrepare) =>
        new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
        {
            MaxPoolSize = 1,
            MaxAutoPrepare = autoPrepare ? 20 : 0,
            AutoPrepareMinUsages = 2,
            CommandTimeout = 30,
            // Its own pool, whatever another test in the process already opened
            ApplicationName = "swap" + Guid.NewGuid().ToString("N")[..8]
        }.ConnectionString;

    protected static async Task<NpgsqlConnection> OpenAsync(string connectionString = null)
    {
        var conn = new NpgsqlConnection(connectionString ?? ConnectionSource.ComplianceConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    protected static async Task ExecuteAsync(string sql)
    {
        await using var conn = await OpenAsync();
        await ExecuteAsync(conn, sql);
    }

    protected static async Task<int> ExecuteAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        return await cmd.ExecuteNonQueryAsync();
    }

    protected static async Task<T> ScalarAsync<T>(string sql)
    {
        await using var conn = await OpenAsync();
        return await ScalarAsync<T>(conn, sql);
    }

    protected static async Task<T> ScalarAsync<T>(NpgsqlConnection conn, string sql, NpgsqlTransaction tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    protected static async Task<List<string>> ListAsync(string sql)
    {
        await using var conn = await OpenAsync();
        return await ListAsync(conn, sql);
    }

    protected static async Task<List<string>> ListAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        await using var reader = await cmd.ExecuteReaderAsync();
        var list = new List<string>();
        while (await reader.ReadAsync()) list.Add(reader.GetString(0));
        return list;
    }

    /// <summary>
    ///     Every statement that moves a table from one schema to another. For a partitioned table that is one per member of
    ///     the partition tree, because <c>SET SCHEMA</c> on the parent leaves its partitions where they are.
    /// </summary>
    protected static Task<List<string>> StatementsToMoveAsync(NpgsqlConnection conn, string from, string to, string table,
        NpgsqlTransaction tx = null) =>
        ListAsync(conn,
            $"""
             select format('alter table %I.%I set schema {to}', n.nspname, c.relname)
             from (select '{from}.{table}'::regclass::oid as relid
                   union select relid::oid from pg_partition_tree('{from}.{table}'::regclass)) t
             join pg_class c on c.oid = t.relid
             join pg_namespace n on n.oid = c.relnamespace
             order by c.relname
             """, tx);

    /// <summary>Does the swap and leaves its transaction open, holding every lock.</summary>
    protected async Task<OpenSwap> BeginSwapAsync(params string[] tables)
    {
        var conn = await OpenAsync();
        var tx = await conn.BeginTransactionAsync();
        var swap = new OpenSwap(conn, tx, await ScalarAsync<int>(conn, "select pg_backend_pid()", tx));

        foreach (var table in tables.DefaultIfEmpty(DocTable))
        {
            // Read both lists first: once the live table has moved, its name no longer resolves
            var statements = await StatementsToMoveAsync(conn, Live, Retired, table, tx);
            statements.AddRange(await StatementsToMoveAsync(conn, Shadow, Live, table, tx));
            foreach (var statement in statements) await ExecuteAsync(conn, statement, tx);
        }

        return swap;
    }

    protected async Task SwapAsync(params string[] tables)
    {
        await using var swap = await BeginSwapAsync(tables);
        await swap.Transaction.CommitAsync();
    }

    /// <summary>Waits until <paramref name="howMany" /> sessions wait for a lock the given session holds.</summary>
    protected static async Task WaitUntilBlockedByAsync(int pid, int howMany = 1)
    {
        await using var conn = await OpenAsync();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            var blocked = await ScalarAsync<long>(conn,
                $"select count(*) from pg_stat_activity where wait_event_type = 'Lock' and {pid} = any(pg_blocking_pids(pid))");
            if (blocked >= howMany) return;
            await Task.Delay(10);
        }

        throw new TimeoutException($"Expected {howMany} session(s) to wait for backend {pid}");
    }

    // FOR TABLES IN SCHEMA
    protected static async Task SkipBeforePostgreSql15Async() =>
        Assert.SkipUnless(int.Parse(await ScalarAsync<string>("select current_setting('server_version_num')")) >= 150000, "Needs PostgreSQL 15");

    protected static Task<uint> OidOfAsync(string qualifiedName) =>
        ScalarAsync<uint>($"select coalesce(to_regclass('{qualifiedName}')::oid, 0::oid)");

    protected sealed record OpenSwap(NpgsqlConnection Connection, NpgsqlTransaction Transaction, int Pid): IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await Transaction.DisposeAsync();
            }
            catch (NpgsqlException)
            {
                // The test killed this backend
            }

            await Connection.DisposeAsync();
        }
    }
}
