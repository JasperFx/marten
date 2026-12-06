#nullable enable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Descriptors;
using Weasel.Core.Migrations;

namespace Marten.Storage;

/// <summary>
///     #6229. The <see cref="IDatabaseSource" /> Marten registers for Weasel's <c>db-apply</c>, <c>db-assert</c> and
///     friends when <see cref="StoreOptions.CreateDatabasesForTenants" /> is configured. Those commands never start the
///     host, so <c>MartenActivator</c> never creates the databases; this creates them before handing them over. It
///     never drops one: <c>DropExisting()</c> applies only when the host starts.
/// </summary>
internal class DatabaseCreatingSource: IDatabaseSource
{
    private readonly DocumentStore _store;

    private DatabaseCreatingSource(DocumentStore store)
    {
        _store = store;
    }

    /// <summary>
    ///     The store's tenancy itself, as always, unless the store creates databases.
    /// </summary>
    public static IDatabaseSource For(DocumentStore store)
    {
        return store.Options.CreateDatabases == null ? store.Tenancy : new DatabaseCreatingSource(store);
    }

    public async ValueTask<IReadOnlyList<IDatabase>> BuildDatabases()
    {
        // Every Weasel db-* command comes through here, db-list and db-assert included: create what is missing, but
        // never drop a database from the command line, whatever DropExisting() says
        await _store.EnsureConfiguredDatabasesCreatedAsync(applyDropExisting: false, CancellationToken.None)
            .ConfigureAwait(false);
        return await _store.Tenancy.BuildDatabases().ConfigureAwait(false);
    }

    public DatabaseCardinality Cardinality => _store.Tenancy.Cardinality;

    public ValueTask<DatabaseUsage> DescribeDatabasesAsync(CancellationToken token)
        => _store.Tenancy.DescribeDatabasesAsync(token);

    public override string ToString() => _store.Tenancy.ToString() ?? nameof(DatabaseCreatingSource);
}
