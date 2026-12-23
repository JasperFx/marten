using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Marten.Events.Schema;
using Marten.Schema;
using Npgsql;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Weasel.Postgresql.Connections;
using Weasel.Postgresql.Migrations;

namespace Marten.Storage;

public interface ISingleServerMultiTenancy
{
    /// <summary>
    ///     Use to seed tenant database names for Marten database management
    /// </summary>
    /// <param name="tenantIds"></param>
    /// <returns></returns>
    ISingleServerMultiTenancy WithTenants(params string[] tenantIds);

    /// <summary>
    ///     Add the previous tenantIds to the named database
    /// </summary>
    /// <param name="databaseName"></param>
    /// <returns></returns>
    ISingleServerMultiTenancy InDatabaseNamed(string databaseName);

    /// <summary>
    ///     The command timeout for <c>CREATE DATABASE</c> and <c>DROP DATABASE</c> when a tenant's database is
    ///     provisioned. Two minutes by default. Every other command keeps the store's command timeout, which is
    ///     usually tuned for queries and can be too short for creating a database on a busy server. It only ever
    ///     lengthens the timeout: a longer store command timeout is kept. <see cref="TimeSpan.Zero" /> means no
    ///     limit (marten#6060).
    /// </summary>
    TimeSpan ProvisioningCommandTimeout { get; set; }

    /// <summary>
    ///     #6245: the tenants of each database this tenancy knows about, keyed by database name, without creating a
    ///     database or opening a connection. It lists every database configured with <see cref="WithTenants" /> and
    ///     <see cref="InDatabaseNamed" />, whether or not it exists yet, and each tenant this process has resolved at
    ///     runtime. A dynamic tenant, one that was never configured, appears only once this process has opened a
    ///     session or otherwise resolved it.
    /// </summary>
    /// <remarks>
    ///     <c>IDocumentStore.Storage.AllDatabases()</c> and <c>ITenancy.DescribeDatabasesAsync()</c> answer with the
    ///     same tenants on each database, but build every configured database first, which runs <c>CREATE DATABASE</c>
    ///     for any that is missing.
    /// </remarks>
    IReadOnlyDictionary<string, IReadOnlyList<string>> TenantsByDatabase();
}

internal class SingleServerMultiTenancy: SingleServerDatabaseCollection<MartenDatabase>, ITenancy,
    ISingleServerMultiTenancy, ITenancyWithMasterDatabase, IAsyncDisposable
{
    private readonly Lazy<NpgsqlDataSource> _masterDataSource;
    private readonly StoreOptions _options;

    private readonly Dictionary<string, string> _tenantToDatabase = new();

    private string[] _lastTenantIds;

    private PostgresqlDatabase _tenantDatabase;

    private ImHashMap<string, Tenant> _tenants = ImHashMap<string, Tenant>.Empty;

    private readonly INpgsqlDataSourceFactory _dataSourceFactory;
    private readonly string _masterConnectionString;

    // #6229: configured databases the read-only commands found missing, built here without CREATE DATABASE so that
    // db-assert can fail on them and db-list can list them. Creating one (db-apply, resources setup) publishes this
    // same instance into the base collection's cache, through buildDatabase().
    private readonly Dictionary<string, MartenDatabase> _notYetCreated = new();

    public SingleServerMultiTenancy(
        INpgsqlDataSourceFactory dataSourceFactory,
        string masterConnectionString,
        StoreOptions options
    ): base(dataSourceFactory, masterConnectionString)
    {
        _options = options;
        _dataSourceFactory = dataSourceFactory;
        _masterConnectionString = masterConnectionString;
        Cleaner = new CompositeDocumentCleaner(this, options);

        _masterDataSource =
            new Lazy<NpgsqlDataSource>(() => options.NpgsqlDataSourceFactory.Create(masterConnectionString));
    }

    public DatabaseCardinality Cardinality => DatabaseCardinality.DynamicMultiple;

    public ISingleServerMultiTenancy WithTenants(params string[] tenantIds)
    {
        _lastTenantIds = tenantIds;

        foreach (var tenantId in tenantIds) _tenantToDatabase[tenantId] = tenantId;
        return this;
    }

    public ISingleServerMultiTenancy InDatabaseNamed(string databaseName)
    {
        foreach (var tenantId in _lastTenantIds) _tenantToDatabase[tenantId] = databaseName;

        return this;
    }

    // #6245: every database this tenancy built, once each. A database built for its configured tenants is not
    // necessarily in _tenants, and several tenants can share one database.
    public void Dispose()
    {
        foreach (var database in AllDatabases()) database.Dispose();
        foreach (var database in takeNotYetCreated()) database.Dispose();
    }

    // #4874: async teardown mirror of Dispose() so DocumentStore.DisposeAsync() runs each tenant
    // database's OwnsDataSource-aware async disposal rather than the blocking sync chain.
    public async ValueTask DisposeAsync()
    {
        foreach (var database in AllDatabases())
        {
            await database.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var database in takeNotYetCreated())
        {
            await database.DisposeAsync().ConfigureAwait(false);
        }
    }

    private MartenDatabase[] takeNotYetCreated()
    {
        lock (_notYetCreated)
        {
            var databases = _notYetCreated.Values.ToArray();
            _notYetCreated.Clear();
            return databases;
        }
    }

    public ValueTask<IMartenDatabase> FindDatabase(DatabaseId id)
    {
        // Not worried about this being optimized at all
        var database = AllDatabases().FirstOrDefault(x => x.Id == id);
        if (database == null)
        {
            throw new ArgumentOutOfRangeException(nameof(id), $"Requested database {id.Identity} cannot be found");
        }

        return ValueTask.FromResult<IMartenDatabase>(database);
    }

    public Tenant GetTenant(string tenantId)
    {
        if (_tenants.TryFind(tenantId, out var tenant))
        {
            return tenant;
        }

        // #5985: the synchronous twin of FindOrCreateDatabase(databaseName), so an uncached tenant no longer blocks
        // a pool thread on the asynchronous existence check and CREATE DATABASE (weasel#839). #6244: straight to the
        // database, as GetTenantAsync does. Going through a tenant lookup for the database name cached the database
        // as a tenant of the same name.
        var database = FindOrCreateDatabaseSynchronously(databaseNameFor(tenantId));

        return recordTenant(tenantId, database);
    }

    /// <summary>
    ///     #6245: answered from the configured map, without resolving the tenant. Resolving it ran
    ///     <c>CREATE DATABASE</c> for a tenant id nobody configured, only to answer no.
    /// </summary>
    public bool IsTenantStoredInCurrentDatabase(IMartenDatabase database, string tenantId)
    {
        if (_tenants.TryFind(tenantId, out var tenant))
        {
            return ReferenceEquals(database, tenant.Database);
        }

        return database.Identifier == databaseNameFor(tenantId);
    }

    public async ValueTask<Tenant> GetTenantAsync(string tenantId)
    {
        if (_tenants.TryFind(tenantId, out var tenant))
        {
            return tenant;
        }

        var database = await base.FindOrCreateDatabase(databaseNameFor(tenantId)).ConfigureAwait(false);

        return recordTenant(tenantId, database);
    }

    private string databaseNameFor(string tenantId)
    {
        return _tenantToDatabase.TryGetValue(tenantId, out var databaseName) ? databaseName : tenantId;
    }

    private Tenant recordTenant(string tenantId, MartenDatabase database)
    {
        // #6245: as MasterTableTenancy does, so the database says which tenants it holds. The configured ones are
        // filled when the database is built.
        database.AddTenantId(tenantId);

        var tenant = new Tenant(tenantId, database);
        _tenants = _tenants.AddOrUpdate(tenantId, tenant);

        return tenant;
    }

    /// <summary>
    ///     Is this the name of a database that configured tenants were mapped onto with <c>InDatabaseNamed</c>, rather
    ///     than a tenant id?
    /// </summary>
    private bool isMappedDatabaseName(string identifier)
    {
        return !_tenants.TryFind(identifier, out _) && !_tenantToDatabase.ContainsKey(identifier) &&
               _tenantToDatabase.ContainsValue(identifier);
    }

    public async ValueTask<IMartenDatabase> FindOrCreateDatabase(string tenantIdOrDatabaseIdentifier)
    {
        var identifier = _options.TenantIdStyle.MaybeCorrectTenantId(tenantIdOrDatabaseIdentifier);

        // #6244: a database name is not a tenant, so build the database without recording a tenant of that name
        if (isMappedDatabaseName(identifier))
        {
            return await base.FindOrCreateDatabase(identifier).ConfigureAwait(false);
        }

        var tenant = await GetTenantAsync(identifier).ConfigureAwait(false);
        return tenant.Database;
    }

    /// <summary>
    /// #5400 — resolve only what is already known, and never create a database on the way.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This tenancy creates a PostgreSQL database per tenant, and on a cache miss
    /// <see cref="GetTenantAsync"/> falls back to <c>databaseName = tenantId</c> before calling the base
    /// <c>SingleServerDatabaseCollection.FindOrCreateDatabase</c>, which issues CREATE DATABASE for a name
    /// that does not exist yet. So an unrecognized id reaching that path through a diagnostics read would
    /// create a database named after the typo. Answer from the registered maps instead, and null otherwise.
    /// <see cref="FindOrCreateDatabase"/> itself is untouched — create-on-demand is its documented job and
    /// is pinned by <c>build_database_on_the_fly</c>.
    /// </para>
    /// <para>
    /// #6245: a configured tenant is looked up by the name of the database it is mapped to. It used to be looked
    /// up by its own id, which missed every tenant mapped with <c>InDatabaseNamed</c> until something resolved
    /// that tenant. When this process has not built the database yet, it is built only if it already exists on
    /// the server, so the lookup still never issues <c>CREATE DATABASE</c>, and a configured tenant whose
    /// database does not exist answers null.
    /// </para>
    /// </remarks>
    public async ValueTask<IMartenDatabase?> TryFindDatabase(string tenantIdOrDatabaseIdentifier)
    {
        var tenantId = _options.TenantIdStyle.MaybeCorrectTenantId(tenantIdOrDatabaseIdentifier);

        if (_tenants.TryFind(tenantId, out var tenant))
        {
            return tenant.Database;
        }

        // Known tenant that has not been materialized yet, or the database name it was mapped onto.
        string databaseName;
        if (_tenantToDatabase.TryGetValue(tenantId, out var mapped))
        {
            databaseName = mapped;
        }
        else if (_tenantToDatabase.ContainsValue(tenantId))
        {
            databaseName = tenantId;
        }
        else
        {
            return null;
        }

        var cached = AllDatabases().FirstOrDefault(x => x.Identifier == databaseName);
        if (cached != null)
        {
            return cached;
        }

        if (!await databaseExistsAsync(databaseName).ConfigureAwait(false))
        {
            return null;
        }

        // The database exists, so this only builds this process's MartenDatabase for it
        return await base.FindOrCreateDatabase(databaseName).ConfigureAwait(false);
    }

    private async Task<bool> databaseExistsAsync(string databaseName)
    {
        // ITenancy.TryFindDatabase takes no token
        await using var conn = await _masterDataSource.Value.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        return await conn.DatabaseExists(databaseName, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    ///     #6244: there is no default tenant to fall back on, as with the master-table and sharded tenancies. This
    ///     used to answer with the first tenant this process had resolved, picked from an <c>ImHashMap</c> in hash
    ///     order, so tenant-less work landed in an arbitrary tenant's database as that tenant.
    /// </summary>
    public Tenant Default => throw new NotSupportedException(
        "The default tenant is not supported with MultiTenantedWithSingleServer() multi-tenancy, where every tenant has its own database. All operations require a tenant id.");

    public IReadOnlyDictionary<string, IReadOnlyList<string>> TenantsByDatabase()
    {
        var tenants = new Dictionary<string, List<string>>();

        void add(string databaseName, string tenantId)
        {
            if (!tenants.TryGetValue(databaseName, out var list))
            {
                list = new List<string>();
                tenants[databaseName] = list;
            }

            list.Fill(tenantId);
        }

        foreach (var pair in _tenantToDatabase) add(pair.Value, pair.Key);
        foreach (var entry in _tenants.Enumerate()) add(entry.Value.Database.Identifier, entry.Key);

        return tenants.ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Value);
    }

    public IDocumentCleaner Cleaner { get; }

    public async ValueTask<IReadOnlyList<IDatabase>> BuildDatabases()
    {
        // This just guarantees that all databases are built. #6244: as databases, not through a tenant lookup,
        // which cached each database name as a tenant
        foreach (var databaseName in _tenantToDatabase.Values.Distinct())
        {
            await base.FindOrCreateDatabase(databaseName).ConfigureAwait(false);
        }

        return [..masterDatabase(), ..AllDatabases()];
    }

    // #6420: the tools that migrate a store have to see the master database, but only when there is something in it
    private IEnumerable<IDatabase> masterDatabase()
        => _options.Projections.UsesRollouts ? [TenantDatabase] : [];

    /// <summary>
    ///     #6229: the read-only twin of <see cref="BuildDatabases" />, for the command line and the stateful resources.
    ///     Every configured database, and every one this process has built, without creating any: a configured database
    ///     that does not exist yet is built here without <c>CREATE DATABASE</c> and named in <c>Missing</c>.
    ///     <see cref="CreateConfiguredDatabasesAsync" /> or <see cref="EnsureCreatedAsync" /> creates it later, for
    ///     <c>db-apply</c> and <c>resources setup</c>. Runtime use (sessions, <see cref="BuildDatabases" />) is unchanged.
    /// </summary>
    internal async Task<(IReadOnlyList<IDatabase> Databases, IReadOnlyList<string> Missing)> BuildDatabasesWithoutCreatingAsync()
    {
        var missing = new List<string>();
        var notYetCreated = new List<IDatabase>();

        foreach (var databaseName in _tenantToDatabase.Values.Distinct())
        {
            if (AllDatabases().Any(x => x.Identifier == databaseName)) continue;

            if (await databaseExistsAsync(databaseName).ConfigureAwait(false))
            {
                // It exists, so this only builds this process's MartenDatabase for it
                await base.FindOrCreateDatabase(databaseName, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            missing.Add(databaseName);
            notYetCreated.Add(notYetCreatedDatabase(databaseName));
        }

        return ([..masterDatabase(), ..AllDatabases(), ..notYetCreated], missing);
    }

    /// <summary>
    ///     #6229: create every configured database that is missing. <c>resources setup</c>, <c>db-apply</c> (through
    ///     <see cref="EnsureCreatedAsync" />) and <c>AddResourceSetupOnStartup()</c> come here.
    /// </summary>
    internal async Task CreateConfiguredDatabasesAsync()
    {
        await BuildDatabases().ConfigureAwait(false);
    }

    /// <summary>
    ///     #6229: create the database behind one that <see cref="BuildDatabasesWithoutCreatingAsync" /> found missing,
    ///     before <c>db-apply</c> migrates it. A no-op for any database that exists.
    /// </summary>
    internal async Task EnsureCreatedAsync(MartenDatabase database, CancellationToken token)
    {
        bool notYetCreated;
        lock (_notYetCreated)
        {
            notYetCreated = _notYetCreated.TryGetValue(database.Identifier, out var pending) &&
                            ReferenceEquals(pending, database);
        }

        if (notYetCreated)
        {
            await base.FindOrCreateDatabase(database.Identifier, token).ConfigureAwait(false);
        }
    }

    private MartenDatabase notYetCreatedDatabase(string databaseName)
    {
        lock (_notYetCreated)
        {
            if (!_notYetCreated.TryGetValue(databaseName, out var database))
            {
                database = newDatabase(databaseName, _dataSourceFactory.Create(_masterConnectionString, databaseName));
                _notYetCreated[databaseName] = database;
            }

            return database;
        }
    }

    public PostgresqlDatabase TenantDatabase
    {
        get
        {
            _tenantDatabase ??= new MasterDatabase(_masterDataSource.Value, _options);
            return _tenantDatabase;
        }
    }

    public async ValueTask<DatabaseUsage> DescribeDatabasesAsync(CancellationToken token)
    {
        await BuildDatabases().ConfigureAwait(false);

        // Tracking the databases against Marten's identifier
        var dict = new Dictionary<string, DatabaseDescriptor>();
        foreach (var db in AllDatabases()) dict[db.Identifier] = db.Describe();

        // #6245: each database carries its own tenants, so the descriptors already have them
        return new DatabaseUsage
        {
            Cardinality = DatabaseCardinality.DynamicMultiple, Databases = dict.Values.ToList()
        };
    }

    protected override MartenDatabase buildDatabase(string databaseName, NpgsqlDataSource npgsqlDataSource)
    {
        // #6229: a database the read-only commands built before it existed becomes the one this process uses
        lock (_notYetCreated)
        {
            if (_notYetCreated.Remove(databaseName, out var pending))
            {
                // The factory usually caches data sources by connection string, so this is most likely the one the
                // pending database already holds
                if (!ReferenceEquals(npgsqlDataSource, pending.DataSource) && OwnsDataSource(npgsqlDataSource))
                {
                    npgsqlDataSource.Dispose();
                }

                return pending;
            }
        }

        return newDatabase(databaseName, npgsqlDataSource);
    }

    private MartenDatabase newDatabase(string databaseName, NpgsqlDataSource npgsqlDataSource)
    {
        var database = new MartenDatabase(_options, npgsqlDataSource, databaseName);

        // #6245: every tenant configured into this database. A dynamic tenant is added when it is resolved.
        foreach (var pair in _tenantToDatabase.Where(x => x.Value == databaseName))
        {
            database.AddTenantId(pair.Key);
        }

        return database;
    }

    internal class MasterDatabase: PostgresqlDatabase
    {
        private readonly StoreOptions _options;

        public MasterDatabase(NpgsqlDataSource dataSource, StoreOptions options): base(new DefaultMigrationLogger(),
            AutoCreate.None, new PostgresqlMigrator(), "MartenMaster", dataSource)
        {
            _options = options;
        }

        // #6420: the one thing Marten can have in this database, and only for a store that uses it
        public override IFeatureSchema[] BuildFeatureSchemas()
        {
            return _options.Projections.UsesRollouts ? [new ProjectionRolloutSchema(_options)] : [];
        }
    }
}
