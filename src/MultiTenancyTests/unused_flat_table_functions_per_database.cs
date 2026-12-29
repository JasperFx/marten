using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Events.Projections.Flattened;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace MultiTenancyTests;

public record GateOpened(int Number);

public class GateProjection: FlatTableProjection
{
    public GateProjection(): base("gates", SchemaNameSource.DocumentSchema)
    {
        Table.AddColumn<Guid>("id").AsPrimaryKey();
        Project<GateOpened>(map => map.Map(x => x.Number));
    }
}

/// <summary>
///     #6521: the functions flat table projections no longer use are dropped in every database of the store
/// </summary>
[Collection("multi-tenancy")]
public class unused_flat_table_functions_per_database
{
    [Fact]
    public async Task are_dropped_in_the_database_of_every_tenant()
    {
        const string schema = "unused_functions";
        string[] databases;

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            databases =
            [
                await TenantDatabases.CreateIfNotExistsAsync(conn, "database1"),
                await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant3")
            ];
        }

        foreach (var database in databases)
        {
            await using var conn = new NpgsqlConnection(database);
            await conn.OpenAsync();
            await conn.CreateCommand($"drop schema if exists {schema} cascade").ExecuteNonQueryAsync();
        }

        await using var store = DocumentStore.For(opts =>
        {
            opts.MultiTenantedDatabases(x =>
            {
                x.AddSingleTenantDatabase(databases[0], "one");
                x.AddSingleTenantDatabase(databases[1], "two");
            });
            opts.DatabaseSchemaName = schema;
            opts.Projections.Add<GateProjection>(ProjectionLifecycle.Inline);
        });

        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        foreach (var database in databases)
        {
            await using var conn = new NpgsqlConnection(database);
            await conn.OpenAsync();
            await conn.CreateCommand($@"
CREATE OR REPLACE FUNCTION {schema}.mt_upsert_gates_gateopened(p_id uuid, p_number integer) RETURNS void LANGUAGE plpgsql
AS $function$
BEGIN
INSERT INTO {schema}.gates (id, number) VALUES (p_id, p_number)
  ON CONFLICT ON CONSTRAINT pkey_gates_id
  DO UPDATE SET number = p_number;
END;
$function$;
").ExecuteNonQueryAsync();
        }

        var function = $"{schema}.mt_upsert_gates_gateopened(uuid,integer)";
        (await store.Advanced.DropUnusedFlatTableFunctionsAsync(CancellationToken.None))
            .ShouldBe([function, function]);

        (await store.Advanced.DropUnusedFlatTableFunctionsAsync(CancellationToken.None)).ShouldBeEmpty();

        foreach (var database in databases)
        {
            await using var conn = new NpgsqlConnection(database);
            await conn.OpenAsync();
            (await conn.CreateCommand(
                    $"select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = '{schema}' and p.proname like 'mt_upsert_gates%'")
                .ExecuteScalarAsync()).ShouldBe(0L);
        }
    }
}
