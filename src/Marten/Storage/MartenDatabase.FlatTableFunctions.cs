#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;

namespace Marten.Storage;

/// <summary>
///     A function that a flat table projection was written through before Marten 10.8 (#6521)
/// </summary>
internal sealed record FlatTableFunction(string Schema, string Name, string TableName);

public partial class MartenDatabase
{
    // The name alone is not proof: mt_upsert_a_b is the function of the event type B in the flat table a, and of
    // the document type with the alias a_b. The function of a flat table is in PL/pgSQL, returns nothing and names
    // its table. The one of a document, from before Marten 9, returns its version.
    // The cast to "name" cuts a long name as PostgreSQL did when the function was created.
    private const string FindFlatTableFunctions = """
        select p.oid::regprocedure::text
        from pg_catalog.pg_proc p
        inner join pg_catalog.pg_namespace n on n.oid = p.pronamespace
        inner join pg_catalog.pg_language l on l.oid = p.prolang
        inner join unnest($1::text[], $2::text[], $3::text[]) as f (schema_name, function_name, table_name)
            on n.nspname = f.schema_name::name and p.proname = f.function_name::name
        where p.prokind = 'f' and l.lanname = 'plpgsql' and p.prorettype = 'void'::regtype
            and strpos(lower(p.prosrc), lower(f.table_name)) > 0
        order by 1
        """;

    internal async Task<IReadOnlyList<string>> DropFlatTableFunctionsAsync(
        IReadOnlyList<FlatTableFunction> functions, CancellationToken token)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);

        // PostgreSQL writes the schema of a function only when it is not in the search path
        await using (var path = new NpgsqlCommand("set local search_path = pg_catalog", conn, tx))
        {
            await path.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        var found = new List<string>();
        await using (var cmd = new NpgsqlCommand(FindFlatTableFunctions, conn, tx))
        {
            foreach (var values in new[]
                     {
                         functions.Select(x => x.Schema).ToArray(), functions.Select(x => x.Name).ToArray(),
                         functions.Select(x => x.TableName).ToArray()
                     })
            {
                cmd.Parameters.Add(new NpgsqlParameter
                {
                    Value = values, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text
                });
            }

            await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                found.Add(reader.GetString(0));
            }
        }

        foreach (var function in found)
        {
            // Quoted by PostgreSQL. "if exists" for another node that does the same at the same time.
            await using var drop = new NpgsqlCommand($"drop function if exists {function}", conn, tx);
            await drop.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        await tx.CommitAsync(token).ConfigureAwait(false);

        return found;
    }
}
