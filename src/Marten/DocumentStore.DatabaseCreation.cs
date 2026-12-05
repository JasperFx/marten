#nullable enable
using System.Threading;
using System.Threading.Tasks;
using Marten.Schema;

namespace Marten;

public partial class DocumentStore
{
    private readonly SemaphoreSlim _databaseCreationLock = new(1, 1);
    private bool _configuredDatabasesCreated;

    /// <summary>
    ///     #6229. Run the <see cref="StoreOptions.CreateDatabasesForTenants" /> rules, once per store, before anything
    ///     touches the databases they create. Every path that sets a database up comes through here first: the
    ///     <c>MartenActivator</c> hosted service, the stateful resources behind <c>AddResourceSetupOnStartup()</c> and
    ///     <c>resources setup</c>, and the database source behind <c>db-apply</c> / <c>db-assert</c>. A no-op when no
    ///     database creation is configured.
    /// </summary>
    internal async Task EnsureConfiguredDatabasesCreatedAsync(CancellationToken token)
    {
        var configure = Options.CreateDatabases;
        if (configure == null || _configuredDatabasesCreated) return;

        await _databaseCreationLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_configuredDatabasesCreated) return;

            await new DatabaseGenerator().CreateDatabasesAsync(Tenancy, configure, token).ConfigureAwait(false);

            _configuredDatabasesCreated = true;
        }
        finally
        {
            _databaseCreationLock.Release();
        }
    }
}
