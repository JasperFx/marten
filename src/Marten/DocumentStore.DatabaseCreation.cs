#nullable enable
using System.Threading;
using System.Threading.Tasks;
using Marten.Schema;

namespace Marten;

public partial class DocumentStore
{
    private readonly SemaphoreSlim _databaseCreationLock = new(1, 1);
    private bool _missingDatabasesCreated;
    private bool _dropExistingApplied;

    /// <summary>
    ///     #6229. Run the <see cref="StoreOptions.CreateDatabasesForTenants" /> rules, once per store, before anything
    ///     touches the databases they create. Every path that sets a database up comes through here first: the
    ///     <c>MartenActivator</c> hosted service, the stateful resources behind <c>AddResourceSetupOnStartup()</c> and
    ///     <c>resources setup</c>, and the database source behind Weasel's <c>db-*</c> commands. A no-op when no
    ///     database creation is configured.
    /// </summary>
    /// <param name="applyDropExisting">
    ///     True only where the host is starting (or a test sets its resources up in process). False from the command
    ///     line: there a missing database is created, but <c>DropExisting()</c> never drops one, so <c>db-list</c> or
    ///     <c>resources setup</c> cannot drop a database (marten#6229 follow-up).
    /// </param>
    internal async Task EnsureConfiguredDatabasesCreatedAsync(bool applyDropExisting, CancellationToken token)
    {
        var configure = Options.CreateDatabases;
        if (configure == null || isDone(applyDropExisting)) return;

        await _databaseCreationLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (isDone(applyDropExisting)) return;

            await new DatabaseGenerator().CreateDatabasesAsync(Tenancy, configure, applyDropExisting, token)
                .ConfigureAwait(false);

            _missingDatabasesCreated = true;
            if (applyDropExisting) _dropExistingApplied = true;
        }
        finally
        {
            _databaseCreationLock.Release();
        }
    }

    private bool isDone(bool applyDropExisting) => applyDropExisting ? _dropExistingApplied : _missingDatabasesCreated;
}
