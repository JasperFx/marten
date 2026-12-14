#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Services;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Xunit;

namespace TenantPartitionedEventsTests.Admin;

/// <summary>
/// #6287 (the Marten half of fisher#755): under <see cref="AutoCreate.None" />, <c>AddMartenManagedTenantsAsync</c>
/// applies the events feature itself before it adds partitions (#4641). That apply passed Weasel no logger, and
/// Weasel replaces a missing one with a new <see cref="DefaultMigrationLogger" /> over <see cref="Console.Out" />,
/// so its DDL went to stdout whatever the store's logger was. It now goes to the database's
/// <c>MigrationLogger</c>, which is <see cref="StoreOptions" /> unless the application replaced it.
/// </summary>
public class first_use_ddl_goes_to_the_migration_logger
{
    private static string makeSchema(string suffix) =>
        $"tp_mlog_{Environment.ProcessId}_{Guid.NewGuid():N}".Substring(0, 28) + "_" + suffix;

    private static DocumentStore buildStore(string schema, IMartenLogger? logger = null)
    {
        return DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = schema;
            opts.AutoCreateSchemaObjects = AutoCreate.None;
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.UseTenantPartitionedEvents = true;
            opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
            opts.Policies.AllDocumentsAreMultiTenanted();
            opts.Events.AddEventType<MigrationLoggerProbeEvent>();

            if (logger != null)
            {
                opts.Logger(logger);
            }
        });
    }

    private static async Task dropSchemaAsync(string schema)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        try { await conn.DropSchemaAsync(schema); } catch { }
    }

    [Fact]
    public async Task the_events_features_ddl_goes_to_the_databases_migration_logger()
    {
        var schema = makeSchema("db");
        await dropSchemaAsync(schema);

        try
        {
            using var store = buildStore(schema);

            // Set after the store is built, as an application would
            var ddl = new StringWriter();
            ((PostgresqlDatabase)store.Tenancy.Default.Database).MigrationLogger = new DefaultMigrationLogger(ddl);

            await store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "alpha");

            ddl.ToString().ShouldContain("mt_events");
            ddl.ToString().ShouldContain("mt_streams");
        }
        finally
        {
            await dropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task the_events_features_ddl_goes_to_the_stores_logger_by_default()
    {
        var schema = makeSchema("st");
        await dropSchemaAsync(schema);

        try
        {
            var logger = new SchemaChangeRecorder();
            using var store = buildStore(schema, logger);

            await store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "alpha");

            string.Join(Environment.NewLine, logger.Sql).ShouldContain("mt_events");
        }
        finally
        {
            await dropSchemaAsync(schema);
        }
    }

    private sealed class SchemaChangeRecorder: IMartenLogger
    {
        public List<string> Sql { get; } = new();

        public IMartenSessionLogger StartSession(IQuerySession session) => new NulloMartenLogger();

        public void SchemaChange(string sql)
        {
            lock (Sql)
            {
                Sql.Add(sql);
            }
        }
    }
}

public record MigrationLoggerProbeEvent(string Label);
