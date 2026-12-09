#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Marten.Schema;

namespace Marten;

public partial class DocumentStore
{
    private readonly SemaphoreSlim _databaseCreationLock = new(1, 1);
    private bool _missingDatabasesCreated;
    private bool _dropExistingApplied;

    // #6229: true inside a read-only path that must never create a database (`resources statistics`), and inside the
    // creation itself, so that a migration the tenancy runs while creating cannot come back in here
    private static readonly AsyncLocal<bool> _noDatabaseCreation = new();

    /// <summary>
    ///     #6229. Run the <see cref="StoreOptions.CreateDatabasesForTenants" /> rules, once per store, before anything
    ///     touches the databases they create. Every path that sets a database up comes through here first: the
    ///     <c>MartenActivator</c> hosted service, the stateful resources behind <c>AddResourceSetupOnStartup()</c> and
    ///     <c>resources setup</c>, and a Marten database's own <c>ApplyAllConfiguredChangesToDatabaseAsync()</c> and
    ///     <c>CreateMigrationAsync()</c>, which is how Weasel's <c>db-apply</c> and <c>db-patch</c> create them. The
    ///     read-only commands (<c>db-list</c>, <c>db-assert</c>, <c>db-dump</c>, <c>resources check</c> and
    ///     <c>resources statistics</c>) never come through here: they report a missing database instead. A no-op when
    ///     no database creation is configured.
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

        return await new DatabaseGenerator().FindMissingDatabasesAsync(Tenancy, configure, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     #6229: run a read-only operation, such as <c>resources statistics</c>, that goes through a Marten database's
    ///     <c>CreateMigrationAsync()</c> without letting it create a missing database.
    /// </summary>
    internal static async Task<T> WithoutDatabaseCreationAsync<T>(Func<Task<T>> action)
    {
        // Set inside this async method, so it flows into the action and is undone for the caller
        _noDatabaseCreation.Value = true;
        return await action().ConfigureAwait(false);
    }

    private bool isDone(bool applyDropExisting) => applyDropExisting ? _dropExistingApplied : _missingDatabasesCreated;
}
