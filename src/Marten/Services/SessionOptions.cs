#nullable enable
using System;
using JasperFx.Core.Exceptions;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using JasperFx;
using JasperFx.MultiTenancy;
using Marten.Events.Projections;
using Marten.Exceptions;
using Marten.Internal.OpenTelemetry;
using Marten.Internal.Sessions;
using Marten.Internal.Sessions.Rls;
using Marten.Storage;
using Npgsql;
using IsolationLevel = System.Data.IsolationLevel;

namespace Marten.Services;

public sealed class SessionOptions
{
    /// <summary>
    ///     Add, remove, or reorder local session listeners
    /// </summary>
    public readonly IList<IDocumentSessionListener> Listeners = new List<IDocumentSessionListener>();

    internal CommandRunnerMode Mode { get; private set; }
    internal Tenant? Tenant { get; set; }

    // Note: recent one
    /// <summary>
    /// Define the type of session document tracking you'd like to open.
    /// We recommend using lightweight session, and this is the default.<br/>
    /// Read more in documentation: https://martendb.io/documents/sessions.html.
    /// </summary>
    public DocumentTracking Tracking { get; set; } = DocumentTracking.None;

    /// <summary>
    ///     If not specified, the timeout is resolved from <see cref="StoreOptions.CommandTimeout" /> or, when
    ///     that was left at its default, from the connection string of the database this session works against.
    /// </summary>
    public int? Timeout { get; set; }

    /// <summary>
    ///     #5269: the effective command timeout for this session, in seconds.
    /// </summary>
    /// <remarks>
    ///     Precedence: this session's own <see cref="Timeout" />, then a deliberately-set store-wide
    ///     <see cref="StoreOptions.CommandTimeout" />, then whatever the connection string of the database
    ///     being used asks for, then the store default.
    ///     <para>
    ///     The third step is the fix. Under multi-database tenancy the shard connection strings never reach
    ///     <see cref="StoreOptions.Connection(string)" />, so a <c>Command Timeout</c> on them was silently
    ///     ignored and every batch ran at five seconds — including, in the report behind #5269, a
    ///     215-operation batch against a loaded shard whose connection string asked for 300.
    ///     </para>
    /// </remarks>
    internal int ResolveCommandTimeout(StoreOptions storeOptions)
    {
        if (Timeout.HasValue) return Timeout.Value;

        if (storeOptions.CommandTimeoutIsExplicit) return storeOptions.CommandTimeout;

        return Tenant?.Database.ConfiguredCommandTimeout ?? storeOptions.CommandTimeout;
    }

    /// <summary>
    ///     Default to IsolationLevel.ReadCommitted
    /// </summary>
    public IsolationLevel IsolationLevel { get; set; } = IsolationLevel.ReadCommitted;

    /// <summary>
    ///     Override the tenant id for the requested session
    /// </summary>
    public string TenantId { get; set; } = StorageConstants.DefaultTenantId;

    /// <summary>
    ///     Use to enable or disable optimistic concurrency for just this session
    /// </summary>
    public ConcurrencyChecks ConcurrencyChecks { get; set; } = ConcurrencyChecks.Enabled;

    /// <summary>
    ///     Optional mechanism to open a session with an existing connection
    /// </summary>
    public NpgsqlConnection? Connection { get; internal set; }

    /// <summary>
    ///     Optional mechanism to open a session with an existing transaction
    /// </summary>
    public NpgsqlTransaction? Transaction { get; private set; }

    /// <summary>
    ///     Default is true. If false, Marten will issue commands on IDocumentSession.SaveChanges/SaveChangesAsync,
    ///     but will **not** commit the transaction
    /// </summary>
    public bool OwnsTransactionLifecycle { get; private set; } = true;


    /// <summary>
    ///     Enlist the session in this transaction
    /// </summary>
    public Transaction? DotNetTransaction { get; private set; }

    internal bool OwnsConnection { get; set; } = true;

    /// <summary>
    ///     #5888: a read-only session that must still run on the primary, whatever
    ///     <see cref="MultiHostSettings.ReadSessionPreference" /> says. The async daemon's event loader pairs
    ///     every page it reads with a high-water mark taken on the primary; reading that page from a lagging
    ///     standby returns a short page whose ceiling is the high-water mark, and progression is written past
    ///     events the standby has not replayed yet.
    /// </summary>
    internal bool ReadFromPrimary { get; set; }

    /// <summary>
    ///     QueryAcrossAllDatabasesAsync: read every tenant, or the listed tenants, of conjoined documents and
    ///     events instead of the session's own tenant. Not public.
    /// </summary>
    internal SessionTenantScope? TenantScope { get; set; }

    private List<ProjectionVersionSelector>? _projectionVersions;

    /// <summary>
    ///     Which version of a projection this session uses, for projections that keep their prior version with
    ///     <c>KeepPriorVersion()</c>. Without a selector that is the prior version. One selector for each projection.
    /// </summary>
    public IList<ProjectionVersionSelector> ProjectionVersions => _projectionVersions ??= [];

    /// <summary>
    ///     marten#6420: the projections to use the new version of. Set by the daemon, and otherwise what
    ///     <see cref="ProjectionVersions" /> comes down to when the session opens.
    /// </summary>
    internal ProjectionVersionSet? VersionSet { get; set; }

    /// <summary>
    ///     If set to true, this allows a session to be opened for "any"
    ///     tenant even if the StoreOptions.Advanced.DefaultTenantUsageEnabled is disabled normally
    ///     in this DocumentStore
    /// </summary>
    public bool AllowAnyTenant { get; set; }

    /// <summary>
    ///     #5682: the store's <see cref="AdvancedOptions.ExceptionTransforms" />, picked up when the session is
    ///     initialized so every connection lifetime built from these options reports through them.
    /// </summary>
    internal ExceptionTransforms? ExceptionTransforms { get; private set; }

    /// <summary>
    ///     #5861: the message a synchronous session factory throws when asked for a <c>Serializable</c> session.
    /// </summary>
    internal const string SerializableSessionsMustBeOpenedAsynchronously =
        "Synchronous data access is not supported in Marten 10, and a Serializable session has to open its connection " +
        "and begin its transaction when it is created. Open it with LightweightSerializableSessionAsync(), " +
        "IdentitySerializableSessionAsync(), DirtyTrackedSerializableSessionAsync(), QuerySerializableSessionAsync() " +
        "or OpenSerializableSessionAsync() instead.";

    /// <remarks>
    ///     #5861: the synchronous path can no longer build a <c>Serializable</c> session it owns the connection of,
    ///     because that meant opening the connection and beginning the transaction without awaiting. The
    ///     <c>*SerializableSessionAsync</c> factories go through <see cref="InitializeAsync" /> instead.
    /// </remarks>
    internal IConnectionLifetime Initialize(DocumentStore store, CommandRunnerMode mode,
        OpenTelemetryOptions telemetryOptions)
    {
        if (IsolationLevel == IsolationLevel.Serializable && OwnsConnection && OwnsTransactionLifecycle)
        {
            throw new NotSupportedException(SerializableSessionsMustBeOpenedAsynchronously);
        }

        ExceptionTransforms = store.Options.Advanced.ExceptionTransforms;
        Mode = mode;

        assertTenantWasAskedFor(store);

        Tenant ??= TenantId != StorageConstants.DefaultTenantId ? store.Tenancy.GetTenant(store.Options.TenantIdStyle.MaybeCorrectTenantId(TenantId)) : store.Tenancy.Default;

        assertResolvedTenantIsAllowed(store);

        var innerConnectionLifetime = buildConnectionLifetime(store, mode);

        VersionSet ??= store.ProjectionVersions.Select(_projectionVersions ?? []);
        if (_projectionVersions is { Count: > 0 })
        {
            if (VersionSet != null)
            {
                innerConnectionLifetime = new ProjectionVersionCheckingLifetime(innerConnectionLifetime,
                    store.ProjectionVersions, VersionSet);
            }
        }

        return telemetryOptions.TrackConnections == TrackLevel.None || !MartenTracing.ActivitySource.HasListeners()
            ? innerConnectionLifetime
            : new EventTracingConnectionLifetime(innerConnectionLifetime, Tenant.TenantId, telemetryOptions);
    }

    /// <summary>
    ///     #6244: decide on the tenant that was asked for, before resolving it. With default-tenant usage disabled, a
    ///     session that names no tenant (and no <see cref="Tenant" />, and does not <see cref="AllowAnyTenant" />) is
    ///     refused here. It used to be decided on the tenant <c>Tenancy.Default</c> resolved to, and
    ///     <c>MultiTenantedWithSingleServer</c> answered that with whichever tenant it had resolved first, so a
    ///     tenant-less session was refused only until then and afterwards read and wrote that tenant's data.
    /// </summary>
    private void assertTenantWasAskedFor(DocumentStore store)
    {
        if (Tenant == null && TenantId.IsDefaultTenant())
        {
            assertDefaultTenantUsageIsAllowed(store);
        }
    }

    private void assertResolvedTenantIsAllowed(DocumentStore store)
    {
        if (Tenant == null || Tenant.TenantId == StorageConstants.DefaultTenantId)
        {
            assertDefaultTenantUsageIsAllowed(store);
        }
    }

    private void assertDefaultTenantUsageIsAllowed(DocumentStore store)
    {
        if (!AllowAnyTenant && !store.Options.Advanced.DefaultTenantUsageEnabled)
        {
            throw new DefaultTenantUsageDisabledException();
        }
    }

    private IConnectionLifetime buildConnectionLifetime(DocumentStore store, CommandRunnerMode mode)
    {
        if (!OwnsTransactionLifecycle && mode != CommandRunnerMode.ReadOnly)
        {
            Mode = CommandRunnerMode.External;
        }

        if (store.Options.RlsTenantSessionSetting is { } rls && Tenant is not null)
        {
            return buildRlsConnectionLifetime(store, mode, rls);
        }

        var timeout = ResolveCommandTimeout(store.Options);

        if (OwnsConnection && OwnsTransactionLifecycle)
        {
            return new AutoClosingLifetime(this, store.Options);
        }

        if (Transaction != null)
        {
            return new ExternalTransaction(this) { CommandTimeout = timeout };
        }

        if (DotNetTransaction != null)
        {
            return new AmbientTransactionLifetime(this) { CommandTimeout = timeout };
        }

        if (Connection != null)
        {
            return new TransactionalConnection(this) { CommandTimeout = timeout };
        }

        throw new NotSupportedException("Invalid combination of SessionOptions");
    }

    private IConnectionLifetime buildRlsConnectionLifetime(DocumentStore store, CommandRunnerMode mode, string rls)
    {
        var tenantId = Tenant!.TenantId;
        var timeout = ResolveCommandTimeout(store.Options);

        if (OwnsConnection && OwnsTransactionLifecycle)
        {
            return new RlsAutoClosingLifetime(this, store.Options, tenantId, rls);
        }

        if (Transaction != null)
        {
            return new RlsExternalTransaction(this, tenantId, rls) { CommandTimeout = timeout };
        }

        if (DotNetTransaction != null)
        {
            return new RlsAmbientTransactionLifetime(this, tenantId, rls) { CommandTimeout = timeout };
        }

        if (Connection != null)
        {
            return new RlsTransactionalConnection(this, tenantId, rls) { CommandTimeout = timeout };
        }

        throw new NotSupportedException("Invalid combination of SessionOptions");
    }

    internal AutoClosingLifetime BuildAutoClosingLifetime(DocumentStore store)
    {
        ExceptionTransforms = store.Options.Advanced.ExceptionTransforms;
        return store.Options.RlsTenantSessionSetting is { } rls && Tenant is not null
            ? new RlsAutoClosingLifetime(this, store.Options, Tenant.TenantId, rls)
            : new AutoClosingLifetime(this, store.Options);
    }

    internal async Task<IConnectionLifetime> InitializeAsync(DocumentStore store, CommandRunnerMode mode,
        CancellationToken token)
    {
        ExceptionTransforms = store.Options.Advanced.ExceptionTransforms;
        Mode = mode;

        assertTenantWasAskedFor(store);

        Tenant ??= TenantId != StorageConstants.DefaultTenantId
            ? await store.Tenancy.GetTenantAsync(store.Options.TenantIdStyle.MaybeCorrectTenantId(TenantId)).ConfigureAwait(false)
            : store.Tenancy.Default;

        assertResolvedTenantIsAllowed(store);

        await store.ProjectionVersions.EnsureStartedAsync(token).ConfigureAwait(false);
        VersionSet ??= store.ProjectionVersions.Select(_projectionVersions ?? []);
        if (_projectionVersions is { Count: > 0 })
        {
            if (VersionSet != null)
            {
                await store.ProjectionVersions.AssertReadyAsync(VersionSet, token).ConfigureAwait(false);
            }
        }

        if (!OwnsTransactionLifecycle && mode != CommandRunnerMode.ReadOnly)
        {
            Mode = CommandRunnerMode.External;
        }

        if (store.Options.RlsTenantSessionSetting is { } rls)
        {
            return await buildRlsConnectionLifetimeAsync(store, mode, rls, token).ConfigureAwait(false);
        }

        var timeout = ResolveCommandTimeout(store.Options);

        if (OwnsConnection && OwnsTransactionLifecycle)
        {
            var transaction = mode == CommandRunnerMode.ReadOnly
                ? new ReadOnlyTransactionalConnection(this) { CommandTimeout = timeout }
                : new TransactionalConnection(this) { CommandTimeout = timeout };

            // #5586: unconditionally, not just at Serializable. This builder is reached only from
            // DocumentStore.QuerySerializableSessionAsync / OpenSerializableSessionAsync, which now pin
            // IsolationLevel to Serializable -- and a serializable session is only serializable from the
            // point its transaction opens. Leaving it to the first command meant the sticky connection
            // below carried no transaction at all, so the session was neither serializable nor
            // auto-closing: it just held one connection open for its lifetime with nothing protecting it.
            // #5881: nothing else has this lifetime yet, so a failure here has to give its connection back
            try
            {
                await transaction.BeginTransactionAsync(token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await transaction.DisposeAfterFailureAsync().ConfigureAwait(false);
                throw;
            }

            return transaction;
        }

        if (Transaction != null)
        {
            return new ExternalTransaction(this) { CommandTimeout = timeout };
        }

        if (DotNetTransaction != null)
        {
            return new AmbientTransactionLifetime(this) { CommandTimeout = timeout };
        }

        if (Connection != null)
        {
            return new TransactionalConnection(this) { CommandTimeout = timeout };
        }

        throw new NotSupportedException("Invalid combination of SessionOptions");
    }

    private async Task<IConnectionLifetime> buildRlsConnectionLifetimeAsync(DocumentStore store, CommandRunnerMode mode, string rls, CancellationToken token)
    {
        var tenantId = Tenant!.TenantId;
        var timeout = ResolveCommandTimeout(store.Options);

        if (OwnsConnection && OwnsTransactionLifecycle)
        {
            TransactionalConnection transaction = mode == CommandRunnerMode.ReadOnly
                ? new RlsReadOnlyTransactionalConnection(this, tenantId, rls) { CommandTimeout = timeout }
                : new RlsTransactionalConnection(this, tenantId, rls) { CommandTimeout = timeout };

            // #5586: unconditionally, not just at Serializable. This builder is reached only from
            // DocumentStore.QuerySerializableSessionAsync / OpenSerializableSessionAsync, which now pin
            // IsolationLevel to Serializable -- and a serializable session is only serializable from the
            // point its transaction opens. Leaving it to the first command meant the sticky connection
            // below carried no transaction at all, so the session was neither serializable nor
            // auto-closing: it just held one connection open for its lifetime with nothing protecting it.
            // #5881: nothing else has this lifetime yet, so a failure here has to give its connection back
            try
            {
                await transaction.BeginTransactionAsync(token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await transaction.DisposeAfterFailureAsync().ConfigureAwait(false);
                throw;
            }

            return transaction;
        }

        if (Transaction != null)
        {
            return new RlsExternalTransaction(this, tenantId, rls) { CommandTimeout = timeout };
        }

        if (DotNetTransaction != null)
        {
            return new RlsAmbientTransactionLifetime(this, tenantId, rls) { CommandTimeout = timeout };
        }

        if (Connection != null)
        {
            return new RlsTransactionalConnection(this, tenantId, rls) { CommandTimeout = timeout };
        }

        throw new NotSupportedException("Invalid combination of SessionOptions");
    }


    /// <summary>
    ///     Create a new session options for the supplied connection string
    /// </summary>
    /// <param name="connectionString"></param>
    /// <returns></returns>
    public static SessionOptions ForConnectionString(string connectionString)
    {
        return new SessionOptions
        {
            Connection = new NpgsqlConnection(connectionString),
            OwnsConnection = true,
            OwnsTransactionLifecycle = true
        };
    }

    /// <summary>
    ///     Create a session for all tenants within the supplied database
    /// </summary>
    /// <param name="database"></param>
    /// <returns></returns>
    public static SessionOptions ForDatabase(IMartenDatabase database) =>
        ForDatabase(StorageConstants.DefaultTenantId, database);

    /// <summary>
    ///     Create a session for tenant within the supplied database
    /// </summary>
    /// <param name="tenantId"></param>
    /// <param name="database"></param>
    /// <returns></returns>
    public static SessionOptions ForDatabase(string tenantId, IMartenDatabase database)
    {
        return new SessionOptions
        {
            Tenant = new Tenant(tenantId, database),
            AllowAnyTenant = true,
            OwnsConnection = true,
            OwnsTransactionLifecycle = true,
            Tracking = DocumentTracking.None
        };
    }

    /// <summary>
    ///     Override the document tracking
    /// </summary>
    /// <param name="tracking"></param>
    /// <returns></returns>
    public SessionOptions WithTracking(DocumentTracking tracking)
    {
        Tracking = tracking;
        return this;
    }

    /// <summary>
    ///     Add a single document session listener
    /// </summary>
    /// <param name="listener"></param>
    /// <returns></returns>
    public SessionOptions ListenAt(IDocumentSessionListener listener)
    {
        Listeners.Add(listener);
        return this;
    }

    /// <summary>
    ///     Enlist in the native Npgsql transaction and direct the session
    ///     *not* to own the transactional lifecycle
    /// </summary>
    /// <param name="transaction"></param>
    /// <param name="shouldAutoCommit">
    ///     Optionally specify whether Marten should commit this transaction when SaveChanges() is
    ///     called.
    /// </param>
    /// <returns></returns>
    public static SessionOptions
        ForTransaction(NpgsqlTransaction transaction, bool shouldAutoCommit = false) // TODO -- introduce an enum here.
    {
        return new SessionOptions
        {
            Transaction = transaction,
            Connection = transaction.Connection,
            OwnsConnection = false,
            OwnsTransactionLifecycle = shouldAutoCommit,
            Timeout = transaction.Connection?.CommandTimeout
        };
    }

    /// <summary>
    ///     Create a new session options object using the current, ambient
    ///     transaction scope. NOTE THAT MARTEN'S AUTOMATIC DATABASE MIGRATIONS
    ///     DO NOT WORK USING THIS OPTION
    /// </summary>
    /// <returns></returns>
    public static SessionOptions ForCurrentTransaction()
    {
        return new SessionOptions().EnlistInAmbientTransactionScope();
    }

    /// <summary>
    ///     Enlist the session in the current, ambient transaction scope
    /// </summary>
    public SessionOptions EnlistInAmbientTransactionScope()
    {
        OwnsTransactionLifecycle = false;
        DotNetTransaction = System.Transactions.Transaction.Current!;
        return this;
    }

    public static SessionOptions ForConnection(NpgsqlConnection connection)
    {
        return new SessionOptions
        {
            Connection = connection,
            Timeout = connection.CommandTimeout,
            OwnsConnection = connection.State == ConnectionState.Closed
        };
    }
}

