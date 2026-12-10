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
///     <see cref="StoreOptions.CreateDatabasesForTenants" /> or by <c>MultiTenantedWithSingleServer()</c> is decided
///     here, because the commands find their databases through one <see cref="IDatabaseSource" /> and only differ in
///     what they then call on each database:
///     <list type="bullet">
///         <item><c>db-apply</c> (and <c>resources setup</c>) apply the changes, so they create a missing database first;</item>
///         <item><c>db-assert</c> (and <c>resources check</c>) assert, and <c>db-patch</c> (and <c>resources statistics</c>)
///         build a migration. Neither creates: a missing database fails with a message that names it;</item>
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
        try
        {
            return await CreateMigrationAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (createsDatabases && isMissingDatabase(e))
        {
            throw missingDatabase(e);
        }
    }

    async Task IDatabase.AssertDatabaseMatchesConfigurationAsync(CancellationToken ct)
    {
        try
        {
            await AssertDatabaseMatchesConfigurationAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (createsDatabases && isMissingDatabase(e))
        {
            throw missingDatabase(e);
        }
    }

    private bool createsDatabases => Options.CreateDatabases != null || Options.Tenancy is SingleServerMultiTenancy;

    private InvalidOperationException missingDatabase(Exception inner)
    {
        using var connection = CreateConnection();
        return new InvalidOperationException(
            $"Database '{connection.Database}' does not exist. db-assert, db-patch and the other read-only commands " +
            "never create a database, even where Marten is configured to create it. db-apply or resources setup " +
            "creates it.", inner);
    }

    private async Task createConfiguredDatabasesAsync(CancellationToken ct)
    {
        if (Options.CreateDatabases != null && Options.EventGraph.Store is { } store)
        {
            await store.EnsureConfiguredDatabasesCreatedAsync(applyDropExisting: false, ct).ConfigureAwait(false);
        }

        // A database the read-only discovery built before it existed
        if (Options.Tenancy is SingleServerMultiTenancy singleServer)
        {
            await singleServer.EnsureCreatedAsync(this, ct).ConfigureAwait(false);
        }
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
