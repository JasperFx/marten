using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Schema;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace CoreTests.Bugs;

public partial class schema_migration_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "CoreTests.Bugs.Bug_3145_migration_to_tenanted.can_retrofit_to_multitenanted_later")]
    public async Task can_retrofit_to_multitenanted_later()
    {
        var mapping = new DocumentMapping(typeof(TestDoc), new StoreOptions{DatabaseSchemaName = "bugs"});

        var table = new DocumentTable(mapping);

        using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();

        // This test drives raw DDL and never touches theStore, so it cannot rely on the
        // context having created the schema -- it only ever passed because some other test
        // in the "bugs" schema happened to run first.
        await conn.CreateCommand($"create schema if not exists {mapping.DatabaseSchemaName}")
            .ExecuteNonQueryAsync();

        await table.CreateAsync(conn);

        mapping.TenancyStyle = TenancyStyle.Conjoined;
        var table2 = new DocumentTable(mapping);
        var migration = await SchemaMigration.DetermineAsync(conn, table2);
        await new PostgresqlMigrator().ApplyAllAsync(conn, migration, AutoCreate.CreateOrUpdate);

        var delta = await table2.FindDeltaAsync(conn);

        if (delta.Difference != SchemaPatchDifference.None)
        {
            var writer = new StringWriter();
            delta.WriteUpdate(new PostgresqlMigrator(), writer);

            throw new Exception("Found delta:\n" + writer.ToString());
        }


    }
}

public record TestDoc(Guid Id, string Column);
