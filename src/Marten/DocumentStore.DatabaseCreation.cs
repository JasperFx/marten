#nullable enable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Marten.Schema;
using Marten.Storage;

namespace Marten;

public partial class DocumentStore
{
    private readonly SemaphoreSlim _databaseCreationLock = new(1, 1);
    private bool _missingDatabasesCreated;
    private bool _dropExistingApplied;

    // #6229: true inside the creation itself, so that a migration the tenancy runs while creating cannot come back in
    // here and wait on the lock it already holds
    private static readonly AsyncLocal<bool> _noDatabaseCreation = new();

    /// <summary>
    ///     #6229. Run the <see cref="StoreOptions.CreateDatabasesForTenants" /> rules, once per store, before anything
    ///     touches the databases they create. Every path that sets a database up comes through here first: the
    ///     <c>MartenActivator</c> hosted service, the stateful resources behind <c>AddResourceSetupOnStartup()</c> and
    ///     <c>resources setup</c>, and a Marten database's own <c>ApplyAllConfiguredChangesToDatabaseAsync()</c>, which
    ///     is how Weasel's <c>db-apply</c> creates them. The read-only commands (<c>db-list</c>, <c>db-assert</c>,
    ///     <c>db-patch</c>, <c>db-dump</c>, <c>resources check</c> and <c>resources statistics</c>) never come through
    ///     here: they report a missing database instead. A no-op when no database creation is configured.
    /// </summary>
    /// <param name="applyDropExisting">
    ///     True only where the host is starting (or a test sets its resources up in process). False from the command
    ///     line: there a missing database is created, but <c>DropExisting()</c> never drops one, so <c>db-apply</c> or
    ///     <c>resources setup</c> cannot drop a database (marten#6229 follow-up).
    /// </param>
    internal async Task EnsureConfiguredDatabasesCreatedAsync(bool applyDropExisting, CancellationToken token)
    {
        var configure = Options.CreateDatabases;
        if (configure == null || isDone(applyDropExisting) || _noDatabaseCreation.Value) return;

        await _databaseCreationLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (isDone(applyDropExisting)) return;

            // Flows into everything the creation calls, and is undone when this method returns
            _noDatabaseCreation.Value = true;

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

    /// <summary>
    ///     #6229: the databases the <see cref="StoreOptions.CreateDatabasesForTenants" /> rules name that do not exist
    ///     yet. Creates nothing. Empty when no database creation is configured, or once this store has created them.
    /// </summary>
    internal async Task<IReadOnlyList<MissingTenantDatabase>> FindMissingConfiguredDatabasesAsync(CancellationToken token)
    {
        var configure = Options.CreateDatabases;
        if (configure == null || _missingDatabasesCreated) return [];

        // The rules look each tenant up, and MultiTenantedWithSingleServer() creates a database to look a tenant up.
        // Its own report (SingleServerMultiTenancy.BuildDatabasesWithoutCreatingAsync) covers its databases.
        if (Tenancy is SingleServerMultiTenancy) return [];

        return await new DatabaseGenerator().FindMissingDatabasesAsync(Tenancy, configure, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     #6229: <c>MultiTenantedWithSingleServer()</c> creates its configured databases on discovery at runtime. The
    ///     command line and the stateful resources discover them without creating any, so the setup paths
    ///     (<c>resources setup</c>, <c>AddResourceSetupOnStartup()</c>, <c>IHost.SetupResources()</c>) create them here.
    ///     A no-op for any other tenancy.
    /// </summary>
    internal Task EnsureSingleServerDatabasesCreatedAsync()
    {
        return Tenancy is SingleServerMultiTenancy singleServer
            ? singleServer.CreateConfiguredDatabasesAsync()
            : Task.CompletedTask;
    }

    private bool isDone(bool applyDropExisting) => applyDropExisting ? _dropExistingApplied : _missingDatabasesCreated;
}
