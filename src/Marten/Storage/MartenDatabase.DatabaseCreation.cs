#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using Npgsql;
using Weasel.Core;
using Weasel.Core.Migrations;

namespace Marten.Storage;

/// <summary>
///     #6229. Which Weasel command may create a database configured by
///     <see cref="StoreOptions.CreateDatabasesForTenants" /> is decided here, because the commands find their databases
///     through one <see cref="IDatabaseSource" /> and only differ in what they then call on each database:
///     <list type="bullet">
///         <item><c>db-apply</c> (and <c>resources setup</c>) apply the changes, so they create a missing database first;</item>
///         <item><c>db-patch</c> builds a migration, so it creates a missing database first;</item>
///         <item><c>db-assert</c> (and <c>resources check</c>) assert, which never creates: a missing database fails the
///         assertion with a message that names it;</item>
///         <item><c>db-list</c> and <c>db-dump</c> never touch the database.</item>
///     </list>
///     These re-implement the <see cref="IDatabase" /> members the commands call (Weasel's are not virtual). A database
///     is created, never dropped, here: <c>DropExisting()</c> applies only when the host starts.
/// </summary>
public partial class MartenDatabase
{
    async Task<SchemaPatchDifference> IDatabase.ApplyAllConfiguredChangesToDatabaseAsync(AutoCreate? @override,
        ReconnectionOptions? reconnectionOptions, CancellationToken ct)
    {
        await createConfiguredDatabasesAsync(ct).ConfigureAwait(false);
        return await ApplyAllConfiguredChangesToDatabaseAsync(@override, reconnectionOptions, ct).ConfigureAwait(false);
    }

    async Task<SchemaMigration> IDatabase.CreateMigrationAsync(CancellationToken ct)
    {
        await createConfiguredDatabasesAsync(ct).ConfigureAwait(false);
        return await CreateMigrationAsync(ct).ConfigureAwait(false);
    }

    async Task IDatabase.AssertDatabaseMatchesConfigurationAsync(CancellationToken ct)
    {
        try
        {
            await AssertDatabaseMatchesConfigurationAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (Options.CreateDatabases != null && isMissingDatabase(e))
        {
            await using var connection = CreateConnection();
            throw new InvalidOperationException(
                $"Database '{connection.Database}' does not exist. db-assert only checks, so it never creates a database, " +
                "even with CreateDatabasesForTenants() configured. db-apply, db-patch, resources setup or starting the host " +
                "creates it.", e);
        }
    }

    private Task createConfiguredDatabasesAsync(CancellationToken ct)
    {
        return Options.CreateDatabases != null && Options.EventGraph.Store is { } store
            ? store.EnsureConfiguredDatabasesCreatedAsync(applyDropExisting: false, ct)
            : Task.CompletedTask;
    }

    private static bool isMissingDatabase(Exception? e)
    {
        // INVALID CATALOG NAME, wherever Weasel wrapped it
        for (; e != null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: PostgresErrorCodes.InvalidCatalogName }) return true;
        }

        return false;
    }
}
