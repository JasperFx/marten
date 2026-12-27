#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Services;
using Marten.Storage;
using Npgsql;
using Polly;

namespace Marten.Internal.Sessions;

public partial class QuerySession: IMartenSession, IQuerySession, ITenantedQuerySession<IQuerySession>
{
    public const string SynchronousRemoval =
        "Synchronous data access is not supported in Marten 10. Use the asynchronous equivalent.";

    /// <summary>
    ///     The message of the <see cref="NotSupportedException" /> thrown by the remaining synchronous members.
    ///     Synchronous LINQ operators throw a more specific message that names the asynchronous operator to use.
    /// </summary>
    public const string SynchronousNotSupportedMessage =
        "Synchronous data access is not supported in Marten 10. Use the asynchronous equivalent.";

    internal const string ToPagedListNotSupportedMessage =
        "Synchronous data access is not supported in Marten 10. Use await ToPagedListAsync() instead.";

    internal const char DefaultParameterPlaceholder = '?';

    private readonly DocumentStore _store;
    private readonly ResiliencePipeline _resilience;

    internal virtual DocumentTracking TrackingMode => DocumentTracking.QueryOnly;

    public ISerializer Serializer { get; }

    // #4819: the public ISerializer satisfies IMartenSession.Serializer (new ISerializer); this
    // explicit impl satisfies the narrower IStorageSession.Serializer (IStorageSerializer) — C#
    // interface implementation needs an exact return type, and ISerializer : IStorageSerializer.
    IStorageSerializer IStorageSession.Serializer => Serializer;

    // #4825: concrete Versions satisfies IMartenSession (new VersionTracker); this explicit impl
    // satisfies the narrower IStorageSession.Versions (IVersionTracker).
    IVersionTracker IStorageSession.Versions => Versions;

    public StoreOptions Options { get; }
    public IQueryEventStore Events { get; }

    // jasperfx#669: the read tier of the store-agnostic Events accessor. The public property above
    // is Marten.Events.IQueryEventStore -- Marten's OWN subtype of JasperFx.Events.IQueryEventStore,
    // which the `using Marten.Events;` at the top of this file is what makes the unqualified name
    // resolve to. Interface implementation is not return-type covariant, so it does NOT satisfy
    // IDocumentReadOperations.Events; absent this line the member binds to the throwing default with
    // no compile error. Pinned by DocumentSessionEventsCompliance.
    JasperFx.Events.IQueryEventStore JasperFx.Events.Documents.IDocumentReadOperations.Events => Events;

    // jasperfx#842: the store-agnostic route to vector and hybrid search. An ACCESSOR rather than
    // members named VectorSearchWithScoresAsync / HybridSearchWithScoresAsync, because an instance
    // member of those names would win overload resolution over Marten.PgVector's extension methods at
    // every existing call site -- silently, with different behavior, since it is the extension that
    // knows about tenancy and soft deletes.
    //
    // Explicit, following the Events precedent above, and resolved through StoreOptions rather than
    // implemented here: the search itself is pgvector SQL living in an optional package that core
    // Marten must not depend on.
    JasperFx.Events.Vectors.IDocumentSearchOperations JasperFx.Events.Documents.IDocumentReadOperations.Search
        => Options.SearchOperations?.Invoke(this)
           ?? throw new NotSupportedException(
               "This Marten store has no similarity search configured. Add the Marten.PgVector package "
               + "and call StoreOptions.UsePgVector(), which is what supplies the implementation of "
               + "IDocumentReadOperations.Search.");

    // #5550 / jasperfx#930. Same trap as the two above, but the default it binds to is SLOW rather
    // than throwing, so nothing fails to tell you about it. Marten has sixteen LoadManyAsync
    // overloads and NONE of them takes the token last, so the contract's (ids, token) call matches
    // none of them and resolves to the interface default -- which awaits LoadAsync once per id. The
    // compliance suite loads 2,500 documents through this, and it passed, one round trip at a time.
    Task<IReadOnlyList<T>> JasperFx.Events.Documents.IDocumentReadOperations.LoadManyAsync<T>(
        IEnumerable<Guid> ids, CancellationToken token)
        => LoadManyAsync<T>(token, ids);

    Task<IReadOnlyList<T>> JasperFx.Events.Documents.IDocumentReadOperations.LoadManyAsync<T>(
        IEnumerable<string> ids, CancellationToken token)
        => LoadManyAsync<T>(token, ids);

    protected virtual IQueryEventStore CreateEventStore(DocumentStore store, Tenant tenant)
    {
        return new QueryEventStore(this, store, tenant);
    }

    public IList<IDocumentSessionListener> Listeners { get; } = new List<IDocumentSessionListener>();

    internal SessionOptions SessionOptions { get; }

    /// <summary>
    ///     Which tenants this session reads for conjoined documents and events when a query does not say.
    ///     Null (the normal case) is the session's own tenant.
    /// </summary>
    internal SessionTenantScope? TenantScope { get; }

    /// <summary>
    ///     marten#6420: the projections this session uses the new version of. Null, the normal case, reads the prior
    ///     version of every projection that keeps one.
    /// </summary>
    internal ProjectionVersionSet? VersionSet { get; }

    internal IProviderGraph Providers => _providers;

    /// <summary>
    ///     marten#6420: for a query that does not run on the connection of this session, which checks this itself.
    /// </summary>
    internal ValueTask AssertProjectionVersionsAreReadyAsync(CancellationToken token) =>
        VersionSet == null ? ValueTask.CompletedTask : _store.ProjectionVersions.AssertReadyAsync(VersionSet, token);

    /// <summary>
    ///     Used for code generation
    /// </summary>
#nullable disable

    public IMartenDatabase Database { get; protected set; }

    // #4827: the public IMartenDatabase satisfies IMartenSession.Database (new IMartenDatabase);
    // this explicit impl satisfies the narrower IStorageSession.Database (IStorageDatabase) —
    // interface implementation needs an exact return type, and IMartenDatabase : IStorageDatabase.
    IStorageDatabase IStorageSession.Database => Database;


#nullable enable

    internal QuerySession(
        DocumentStore store,
        SessionOptions sessionOptions,
        IConnectionLifetime connection,
        Tenant? tenant = default
    )
    {
        _store = store;
        TenantId = store.Options.TenantIdStyle.MaybeCorrectTenantId(tenant?.TenantId ?? sessionOptions.Tenant?.TenantId ?? sessionOptions.TenantId);
        Database = tenant?.Database ?? sessionOptions.Tenant?.Database ??
            throw new ArgumentNullException(nameof(SessionOptions.Tenant));

        SessionOptions = sessionOptions;

        // A nested ForTenant() session shares the parent's options, but reads its own tenant
        TenantScope = tenant == null ? sessionOptions.TenantScope : null;

        Listeners.AddRange(store.Options.Listeners);

        if (sessionOptions.Timeout is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionOptions.Timeout),
                "CommandTimeout can't be less than zero");
        }

        Listeners.AddRange(sessionOptions.Listeners);
        VersionSet = sessionOptions.VersionSet;
        _providers = VersionSet?.Providers ?? sessionOptions.Tenant.Database.Providers ??
                     throw new ArgumentNullException(nameof(IMartenDatabase.Providers));

        ConnectionLifetime = connection;
        Serializer = store.Serializer;
        Options = store.Options;

        Events = CreateEventStore(store, tenant ?? sessionOptions.Tenant);

        Logger = store.Options.Logger().StartSession(this);

        _resilience = Options.ResiliencePipeline;
    }

    public ConcurrencyChecks Concurrency { get; protected set; } = ConcurrencyChecks.Enabled;

    public virtual async ValueTask<NpgsqlConnection> GetConnectionAsync(CancellationToken token = default)
    {
        switch (ConnectionLifetime)
        {
            case IAlwaysConnectedLifetime lifetime:
                return await lifetime.OpenConnectionAsync(token).ConfigureAwait(false);
            case ITransactionStarter starter:
            {
                var l = await starter.StartAsync(token).ConfigureAwait(false);
                ConnectionLifetime = l;
                return await l.OpenConnectionAsync(token).ConfigureAwait(false);
            }
            default:
                throw new InvalidOperationException(
                    $"The current lifetime {ConnectionLifetime} is neither a {nameof(IAlwaysConnectedLifetime)} nor a {nameof(ITransactionStarter)}");
        }
    }

    public IMartenSessionLogger Logger
    {
        get => ConnectionLifetime.Logger;
        set => ConnectionLifetime.Logger = value;
    }

    public int RequestCount { get; set; }
    public IDocumentStore DocumentStore => _store;

    public IDocumentSchemaResolver Schema => VersionSet?.Schema ?? Options;

    public IAdvancedSql AdvancedSql => this;
    public Task<T> QueryByPlanAsync<T>(IQueryPlan<T> plan, CancellationToken token = default)
    {
        // This is literally like this *just* to make mocking easier -- even though I don't agree with that often!
        return plan.Fetch(this, token);
    }

    IQuerySession ITenantedQuerySession<IQuerySession>.ForTenant(string tenantId)
    {
        return ForTenant(tenantId);
    }
}
