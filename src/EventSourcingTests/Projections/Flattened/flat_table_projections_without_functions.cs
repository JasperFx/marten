using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections.Flattened;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Projections.Flattened;

/// <summary>
///     #6521: a flat table projection writes with plain statements. It creates no <c>mt_upsert_*</c> function, and
///     the functions an earlier version created stay in the database, unused.
/// </summary>
public class flat_table_projections_without_functions: OneOffConfigurationsContext
{
    private void theValuesProjection()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Add<WriteTableWithGuidIdentifierProjection>(ProjectionLifecycle.Inline);
        });
    }

    [Fact]
    public async Task the_statements_of_the_event_types()
    {
        var projection = new FlatTableProjection("statements", SchemaNameSource.DocumentSchema);
        projection.Table.AddColumn<Guid>("id").AsPrimaryKey();

        var created = new StatementMap<ValuesSet>(projection, []);
        created.Map(x => x.A);
        created.SetValue("status", "it's new");
        created.Increment("revision");

        var changed = new StatementMap<ValuesAdded>(projection, []);
        changed.Increment(x => x.A);
        changed.Decrement("revision");

        StoreOptions(_ => { });
        created.Compile(theStore.Options.EventGraph, projection.Table);
        changed.Compile(theStore.Options.EventGraph, projection.Table);

        // Every column but the key is mapped, so the event creates the row or updates it. The value of the event is
        // the second parameter in both places.
        created.Sql.ShouldBe(
            "INSERT INTO public.statements (id, a, status, revision) VALUES ($1, $2, 'it''s new', 1) ON CONFLICT ON CONSTRAINT pkey_statements_id DO UPDATE SET a = $2, status = 'it''s new', revision = statements.revision + 1");

        // Only some columns are mapped, so the event only updates a row that is there
        changed.Sql.ShouldBe(
            "UPDATE public.statements SET a = statements.a + $2, revision = statements.revision - 1 WHERE id = $1");

        await Task.CompletedTask;
    }

    [Fact]
    public async Task functions_of_an_earlier_version_stay_and_are_not_a_difference()
    {
        theValuesProjection();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        // What Marten 10.7 created for two of the event types
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand($@"
CREATE OR REPLACE FUNCTION {SchemaName}.mt_upsert_values_valuesset(p_id uuid, p_a integer, p_b integer, p_c integer, p_d integer) RETURNS void LANGUAGE plpgsql
AS $function$
BEGIN
INSERT INTO {SchemaName}.""values"" (id, a, b, c, d, status, revision) VALUES (p_id, p_a, p_b, p_c, p_d, 'new', 1)
  ON CONFLICT (id)
  DO UPDATE SET a = p_a, b = p_b, c = p_c, d = p_d, status = 'new', revision = 1;
END;
$function$;

CREATE OR REPLACE FUNCTION {SchemaName}.mt_upsert_values_valuesadded(p_id uuid, p_a integer, p_b integer, p_c integer, p_d integer) RETURNS void LANGUAGE plpgsql
AS $function$
BEGIN
INSERT INTO {SchemaName}.""values"" (id, a, b, c, d, revision, status) VALUES (p_id, p_a, p_b, p_c, p_d, 1, 'old')
  ON CONFLICT (id)
  DO UPDATE SET a = ""values"".a + p_a, b = ""values"".b + p_b, c = ""values"".c + p_c, d = ""values"".d + p_d, revision = ""values"".revision + 1, status = 'old';
END;
$function$;
").ExecuteNonQueryAsync();
        }

        // The store as it starts on the next deployment, against the database of the previous one
        var upgraded = SeparateStore(opts =>
        {
            opts.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            opts.Projections.Add<WriteTableWithGuidIdentifierProjection>(ProjectionLifecycle.Inline);
        });

        // No difference, now and after a migration
        (await upgraded.Storage.Database.CreateMigrationAsync()).Difference.ShouldBe(SchemaPatchDifference.None);
        await upgraded.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        await upgraded.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await upgraded.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        // The functions are still there
        var functions = await upgraded.Storage.Database.Functions();
        functions.Select(x => x.Name).ShouldContain("mt_upsert_values_valuesset");
        functions.Select(x => x.Name).ShouldContain("mt_upsert_values_valuesadded");

        // And the projection writes without them
        var id = Guid.NewGuid();
        await using (var session = upgraded.LightweightSession())
        {
            session.Events.StartStream(id, new ValuesSet { A = 1, B = 2, C = 3, D = 4 },
                new ValuesAdded { A = 10, B = 10, C = 10, D = 10 });
            await session.SaveChangesAsync();
        }

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand($"select a + b + c + d + revision from {SchemaName}.\"values\" where id = :id");
            cmd.AddNamedParameter("id", id);
            ((int)(await cmd.ExecuteScalarAsync())!).ShouldBe(1 + 2 + 3 + 4 + 40 + 2);
        }
    }

    [Fact]
    public async Task a_changed_mapping_migrates_with_the_old_functions_in_place()
    {
        theValuesProjection();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand($@"
CREATE OR REPLACE FUNCTION {SchemaName}.mt_upsert_values_valuesset(p_id uuid, p_a integer, p_b integer, p_c integer, p_d integer) RETURNS void LANGUAGE plpgsql
AS $function$
BEGIN
INSERT INTO {SchemaName}.""values"" (id, a, b, c, d, status, revision) VALUES (p_id, p_a, p_b, p_c, p_d, 'new', 1)
  ON CONFLICT (id)
  DO UPDATE SET a = p_a, b = p_b, c = p_c, d = p_d, status = 'new', revision = 1;
END;
$function$;
").ExecuteNonQueryAsync();
        }

        // The next version maps one more column. That used to change the function's signature as well.
        var changed = SeparateStore(opts =>
        {
            opts.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            opts.Projections.Add<ValuesWithNameProjection>(ProjectionLifecycle.Inline);
        });

        await changed.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await changed.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        var id = Guid.NewGuid();
        await using (var session = changed.LightweightSession())
        {
            session.Events.StartStream(id, new ValuesSet { A = 1, B = 2, C = 3, D = 4, Name = "named" });
            await session.SaveChangesAsync();
        }

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand($"select name from {SchemaName}.\"values\" where id = :id");
            cmd.AddNamedParameter("id", id);
            ((string)(await cmd.ExecuteScalarAsync())!).ShouldBe("named");
        }

        (await changed.Storage.Database.Functions()).Select(x => x.Name).ShouldContain("mt_upsert_values_valuesset");
    }

    // Marten 10.7's functions for the table "values" and two of the event types
    private async Task createOldFunctions()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand($@"
CREATE OR REPLACE FUNCTION {SchemaName}.mt_upsert_values_valuesset(p_id uuid, p_a integer) RETURNS void LANGUAGE plpgsql
AS $function$
BEGIN
UPDATE {SchemaName}.""values"" SET a = p_a
  WHERE id = p_id;
END;
$function$;

CREATE OR REPLACE FUNCTION {SchemaName}.mt_upsert_values_valuesadded(p_id uuid, p_a integer) RETURNS void LANGUAGE plpgsql
AS $function$
BEGIN
UPDATE {SchemaName}.""values"" SET a = ""values"".a + p_a
  WHERE id = p_id;
END;
$function$;
").ExecuteNonQueryAsync();
    }

    private async Task<string[]> upsertFunctions()
    {
        return (await theStore.Storage.Database.Functions()).Select(x => x.Name)
            .Where(x => x.StartsWith("mt_upsert_")).Order().ToArray();
    }

    [Fact]
    public async Task the_unused_functions_are_dropped_on_request_and_only_then()
    {
        theValuesProjection();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await createOldFunctions();

        // Not a function of a flat table: another table's, and one a user wrote
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand($@"
create function {SchemaName}.mt_upsert_other_valuesset(p_id uuid) returns void language plpgsql as $f$ begin update {SchemaName}.""values"" set a = 1; end; $f$;
create function {SchemaName}.mt_upsert_values_valuesset(p_id uuid) returns void language plpgsql as $f$ begin perform 1; end; $f$;
").ExecuteNonQueryAsync();
        }

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await upsertFunctions()).Count(x => x.StartsWith("mt_upsert_values_")).ShouldBe(3);

        (await theStore.Advanced.DropUnusedFlatTableFunctionsAsync(CancellationToken.None)).ShouldBe([
            $"{SchemaName}.mt_upsert_values_valuesadded(uuid,integer)",
            $"{SchemaName}.mt_upsert_values_valuesset(uuid,integer)"
        ]);

        (await upsertFunctions()).ShouldBe(["mt_upsert_other_valuesset", "mt_upsert_values_valuesset"]);

        // Again, with nothing left to do
        (await theStore.Advanced.DropUnusedFlatTableFunctionsAsync(CancellationToken.None)).ShouldBeEmpty();

        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), new ValuesSet { A = 1, B = 2, C = 3, D = 4 });
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task the_upsert_function_of_a_document_with_the_same_name_is_not_dropped()
    {
        theValuesProjection();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        // Before Marten 9 a document had an upsert function as well. This one is of a document with the alias
        // "values_valuesset", which is the name of the table and the event type together.
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand($@"
create function {SchemaName}.mt_upsert_values_valuesset(doc jsonb, docdotnettype varchar, docid uuid, docversion uuid) returns uuid language plpgsql as $function$
declare
  final_version uuid;
begin
insert into {SchemaName}.mt_doc_values_valuesset (""data"", ""mt_dotnet_type"", ""id"", ""mt_version"", mt_last_modified) values (doc, docdotnettype, docid, docversion, transaction_timestamp())
  on conflict (id)
  do update set ""data"" = doc, ""mt_dotnet_type"" = docdotnettype, ""mt_version"" = docversion, mt_last_modified = transaction_timestamp();

  select mt_version from {SchemaName}.mt_doc_values_valuesset into final_version where id = docid;
  return final_version;
end;
$function$;
").ExecuteNonQueryAsync();
        }

        (await theStore.Advanced.DropUnusedFlatTableFunctionsAsync(CancellationToken.None)).ShouldBeEmpty();
        (await upsertFunctions()).ShouldBe(["mt_upsert_values_valuesset"]);
    }
}

public class ValuesWithNameProjection: FlatTableProjection
{
    public ValuesWithNameProjection(): base("values", SchemaNameSource.DocumentSchema)
    {
        Table.AddColumn<Guid>("id").AsPrimaryKey();

        Project<ValuesSet>(cmd =>
        {
            cmd.Map(x => x.A);
            cmd.Map(x => x.B);
            cmd.Map(x => x.C);
            cmd.Map(x => x.D);
            cmd.Map(x => x.Name);

            cmd.SetValue("status", "new");
            cmd.SetValue("revision", 1);
        });
    }
}
