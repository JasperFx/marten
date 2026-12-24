using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Marten.Schema;
using Npgsql;
using Weasel.Core.Migrations;
using Weasel.Core.MultiTenancy;
using Weasel.Postgresql.Connections;

namespace Marten.Storage;

public interface IStaticMultiTenancy
{
    /// <summary>
    ///     Register a database that will hold data for multiple conjoined tenants
    /// </summary>
    /// <param name="connectionString"></param>
    /// <param name="databaseIdentifier">
    ///     A descriptive name for this database. If omitted, this will be derived from the
    ///     connection string
    /// </param>
    /// <returns></returns>
    IDatabaseExpression AddMultipleTenantDatabase(string connectionString, string? databaseIdentifier = null);

    void AddSingleTenantDatabase(string connectionString, string tenantId);
}

public class StaticMultiTenancy: Tenancy, ITenancy, IStaticMultiTenancy, IAsyncDisposable
{
    private readonly INpgsqlDataSourceFactory _dataSourceFactory;
    private ImHashMap<string, MartenDatabase> _databases = ImHashMap<string, MartenDatabase>.Empty;
    private ImHashMap<string, Tenant> _tenants = ImHashMap<string, Tenant>.Empty;

    public StaticMultiTenancy(INpgsqlDataSourceFactory dataSourceFactory, StoreOptions options): base(options)
    {
        _dataSourceFactory = dataSourceFactory;
        Cleaner = new CompositeDocumentCleaner(this, options);
    }

    public ValueTask<DatabaseUsage> DescribeDatabasesAsync(CancellationToken token)
    {
        // Tracking the databases against Marten's identifier
        var dict = new Dictionary<string, DatabaseDescriptor>();
        foreach (var entry in _databases.Enumerate())
        {
            dict[entry.Key] = entry.Value.Describe();
        }

        var usage = new DatabaseUsage
        {
            Cardinality = DatabaseCardinality.StaticMultiple,
            Databases = dict.Values.ToList()
        };

        foreach (var pair in _tenants.Enumerate())
        {
            dict[pair.Value.Database.Identifier].TenantIds.Fill(pair.Key);
        }

        return new ValueTask<DatabaseUsage>(usage);
    }

    public DatabaseCardinality Cardinality => DatabaseCardinality.StaticMultiple;

    public void Dispose()
    {
        foreach (var entry in _tenants.Enumerate())
        {
            entry.Value.Database.Dispose();
        }
    }

    // #4874: async teardown mirror of Dispose() so DocumentStore.DisposeAsync() runs each tenant
    // database's OwnsDataSource-aware async disposal rather than the blocking sync chain.
    public async ValueTask DisposeAsync()
    {
        foreach (var entry in _tenants.Enumerate())
        {
            await entry.Value.Database.DisposeAsync().ConfigureAwait(false);
        }
    }

    public bool IsTenantStoredInCurrentDatabase(IMartenDatabase database, string tenantId)
    {
        if (_databases.TryFind(tenantId, out var expected))
        {
            return ReferenceEquals(database, expected);
        }

        return false;
    }


    /// <summary>
    ///     Register a database that will hold data for multiple conjoined tenants
    /// </summary>
    /// <param name="connectionString"></param>
    /// <param name="databaseIdentifier">
    ///     A descriptive name for this database. If omitted, this will be derived from the
    ///     connection string
    /// </param>
    /// <returns></returns>
    public IDatabaseExpression AddMultipleTenantDatabase(string connectionString, string? databaseIdentifier = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var identifier = databaseIdentifier ?? $"{builder.Database}@{builder.Host}";

        var database = new MartenDatabase(
            Options,
            _dataSourceFactory.Create(connectionString),
            identifier
        );
        _databases = _databases.AddOrUpdate(identifier, database);
        FirstDatabase ??= database;

        return new DatabaseExpression(this, database);
    }

    public void AddSingleTenantDatabase(string connectionString, string tenantId)
    {
        var database = new MartenDatabase(
            Options,
            _dataSourceFactory.Create(connectionString),
            tenantId
        );
        _databases = _databases.AddOrUpdate(tenantId, database);
        FirstDatabase ??= database;

        var expression = new DatabaseExpression(this, database).ForTenants(tenantId);

        if (Default == null)
        {
            expression.AsDefault();
        }
    }

    /// <summary>
    ///     #6420: the first database that was registered, which stays the same when others are added after it.
    ///     The databases themselves are not kept in the order of their registration.
    /// </summary>
    internal MartenDatabase? FirstDatabase { get; private set; }

    public ValueTask<IReadOnlyList<IDatabase>> BuildDatabases()
    {
        var databases = _databases.Enumerate().Select(x => x.Value).ToList();
        return new ValueTask<IReadOnlyList<IDatabase>>(databases);
    }

    ValueTask<IMartenDatabase> ITenancy.FindDatabase(DatabaseId id)
    {
        // Not worried about this being optimized at all
        var database = _databases.Enumerate().Select(x => x.Value).FirstOrDefault(x => x.Id == id);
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

        throw new UnknownTenantIdException(tenantId);
    }

    public Tenant Default { get; private set; }
    public IDocumentCleaner Cleaner { get; }

    public ValueTask<Tenant> GetTenantAsync(string tenantId)
    {
        return new ValueTask<Tenant>(GetTenant(tenantId));
    }

    public ValueTask<IMartenDatabase> FindOrCreateDatabase(string tenantIdOrDatabaseIdentifier)
    {
        if (_databases.TryFind(tenantIdOrDatabaseIdentifier, out var database))
        {
            return new ValueTask<IMartenDatabase>(database);
        }

        if (_tenants.TryFind(tenantIdOrDatabaseIdentifier, out var tenant))
        {
            return new ValueTask<IMartenDatabase>(tenant.Database);
        }

        throw new UnknownTenantIdException(tenantIdOrDatabaseIdentifier);
    }

    public class DatabaseExpression: IDatabaseExpression
    {
        private readonly MartenDatabase _database;
        private readonly StaticMultiTenancy _parent;

        internal DatabaseExpression(StaticMultiTenancy parent, MartenDatabase database)
        {
            _parent = parent;
            _database = database;
        }

        /// <summary>
        ///     Tells Marten that the designated tenant ids are stored in the current database
        /// </summary>
        /// <param name="tenantIds"></param>
        /// <returns></returns>
        public DatabaseExpression ForTenants(params string[] tenantIds)
        {
            foreach (var tenantId in tenantIds)
            {
                var tenant = new Tenant(tenantId, _database);
                _database.AddTenantId(tenantId);
                _parent._tenants = _parent._tenants.AddOrUpdate(tenantId, tenant);
            }

            return this;
        }

        public DatabaseExpression AsDefault()
        {
            _parent.Default = new Tenant(StorageConstants.DefaultTenantId, _database);
            return this;
        }
    }
}

public interface IDatabaseExpression
{
    /// <summary>
    ///     Tells Marten that the designated tenant ids are stored in the current database
    /// </summary>
    /// <param name="tenantIds"></param>
    /// <returns></returns>
    StaticMultiTenancy.DatabaseExpression ForTenants(params string[] tenantIds);
}
