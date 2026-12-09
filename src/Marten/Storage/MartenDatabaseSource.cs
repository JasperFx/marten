#nullable enable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Descriptors;
using Marten.Schema;
using Spectre.Console;
using Weasel.Core.Migrations;

namespace Marten.Storage;

/// <summary>
///     #6229. The <see cref="IDatabaseSource" /> Marten registers for Weasel's <c>db-*</c> commands when
///     <see cref="StoreOptions.CreateDatabasesForTenants" /> is configured. Every one of those commands finds its
///     databases through here, the read-only ones (<c>db-list</c>, <c>db-assert</c>, <c>db-dump</c>) included, so
///     this creates nothing: it names each configured database that does not exist yet and hands the databases over.
///     The commands that change the database (<c>db-apply</c>, <c>db-patch</c>) create a missing one through the
///     Marten database itself; see <c>MartenDatabase.DatabaseCreation.cs</c>.
/// </summary>
internal class MartenDatabaseSource: IDatabaseSource
{
    private readonly DocumentStore _store;

    private MartenDatabaseSource(DocumentStore store)
    {
        _store = store;
    }

    /// <summary>
    ///     The store's tenancy itself, as always, unless the store creates databases.
    /// </summary>
    public static IDatabaseSource For(DocumentStore store)
    {
        return store.Options.CreateDatabases == null ? store.Tenancy : new MartenDatabaseSource(store);
    }

    public async ValueTask<IReadOnlyList<IDatabase>> BuildDatabases()
    {
        // A check or a listing must never create a database: report what is missing and leave it missing
        var missing = await _store.FindMissingConfiguredDatabasesAsync(CancellationToken.None).ConfigureAwait(false);
        foreach (var database in missing)
        {
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(DescribeMissing(database))}[/]");
        }

        return await _store.Tenancy.BuildDatabases().ConfigureAwait(false);
    }

    internal static string DescribeMissing(MissingTenantDatabase database)
    {
        var tenant = database.TenantId == StorageConstants.DefaultTenantId
            ? "the default tenant"
            : $"tenant '{database.TenantId}'";

        return $"Database '{database.DatabaseName}' for {tenant} does not exist. CreateDatabasesForTenants() creates it " +
               "on db-apply, db-patch, resources setup or when the host starts; db-list, db-assert and db-dump never do.";
    }

    public DatabaseCardinality Cardinality => _store.Tenancy.Cardinality;

    public ValueTask<DatabaseUsage> DescribeDatabasesAsync(CancellationToken token)
        => _store.Tenancy.DescribeDatabasesAsync(token);

    public override string ToString() => _store.Tenancy.ToString() ?? nameof(MartenDatabaseSource);
}
