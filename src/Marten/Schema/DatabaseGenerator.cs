using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using Marten.Storage;
using Npgsql;
using Weasel.Core;
using Weasel.Postgresql;

namespace Marten.Schema;

/// <summary>
///     #6229: a database the <c>CreateDatabasesForTenants()</c> rules name that does not exist yet
/// </summary>
internal sealed record MissingTenantDatabase(string TenantId, string DatabaseName);

public sealed class DatabaseGenerator: IDatabaseCreationExpressions
{
    private readonly Dictionary<string, TenantDatabaseCreationExpressions> _configurationPerTenant = new();
    private string _maintenanceDbConnectionString;
    private NpgsqlDataSource _maintenanceDataSource;

    // marten#6060: CREATE DATABASE and DROP DATABASE run under this, not under the store's command timeout
    private TimeSpan _provisioningCommandTimeout = TimeSpan.FromMinutes(2);

    public IDatabaseCreationExpressions ProvisioningCommandTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The provisioning command timeout cannot be negative.");
        }

        _provisioningCommandTimeout = timeout;
        return this;
    }

    public IDatabaseCreationExpressions MaintenanceDatabase(string maintenanceDbConnectionString)
    {
        _maintenanceDbConnectionString = maintenanceDbConnectionString ??
                                         throw new ArgumentNullException(nameof(maintenanceDbConnectionString));

        // last-writer-wins: a connection string supersedes a previously supplied data source
        _maintenanceDataSource = null;

        return this;
    }

    public IDatabaseCreationExpressions MaintenanceDatabase(NpgsqlDataSource maintenanceDataSource)
    {
        _maintenanceDataSource = maintenanceDataSource ??
                                 throw new ArgumentNullException(nameof(maintenanceDataSource));

        // last-writer-wins: the data source supersedes a previously supplied connection string
        _maintenanceDbConnectionString = null;

        return this;
    }

    // #4994: rent the maintenance connection from a caller-supplied NpgsqlDataSource when one was
    // provided (so an Entra ID / managed-identity token provider is honoured), otherwise open a plain
    // connection from the maintenance connection string. The data source is caller-owned and never
    // disposed here — only the returned connection is disposed by the caller.
    private NpgsqlConnection createMaintenanceConnection(string? maintenanceDb)
    {
        return _maintenanceDataSource?.CreateConnection() ?? new NpgsqlConnection(maintenanceDb);
    }

    public ITenantDatabaseCreationExpressions ForTenant(string tenantId = StorageConstants.DefaultTenantId)
    {
        var configurator = new TenantDatabaseCreationExpressions();
        _configurationPerTenant.Add(tenantId, configurator);
        return configurator;
    }

    public Task CreateDatabasesAsync(
        ITenancy tenancy,
        Action<IDatabaseCreationExpressions> configure,
        CancellationToken ct = default
    )
    {
        return CreateDatabasesAsync(tenancy, configure, applyDropExisting: true, ct);
    }

    /// <summary>
    ///     #6229: with <paramref name="applyDropExisting" /> false, a missing database is still created, but an existing
    ///     one is never dropped, whatever <c>DropExisting()</c> says. The command line (Weasel's <c>db-*</c> commands
    ///     and <c>resources setup</c>) runs the rules this way: only starting the host may drop a database.
    /// </summary>
    internal async Task CreateDatabasesAsync(
        ITenancy tenancy,
        Action<IDatabaseCreationExpressions> configure,
        bool applyDropExisting,
        CancellationToken ct = default
    )
    {
        configure(this);

        foreach (var tenantConfig in _configurationPerTenant)
        {
            var tenant = await tenancy.GetTenantAsync(tenantConfig.Key).ConfigureAwait(false);
            var config = tenantConfig.Value;

            await createDbAsync(tenant, config, applyDropExisting, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     #6229: the databases the <c>CreateDatabasesForTenants()</c> rules name that do not exist yet, found with the
    ///     same check those rules use (<c>CheckAgainstPgDatabase()</c> or a connection attempt). Creates nothing.
    ///     The read-only commands (<c>db-list</c>, <c>db-assert</c>) report these instead of creating them.
    /// </summary>
    internal async Task<IReadOnlyList<MissingTenantDatabase>> FindMissingDatabasesAsync(
        ITenancy tenancy,
        Action<IDatabaseCreationExpressions> configure,
        CancellationToken ct = default
    )
    {
        configure(this);

        var missing = new List<MissingTenantDatabase>();
        foreach (var tenantConfig in _configurationPerTenant)
        {
            var tenant = await tenancy.GetTenantAsync(tenantConfig.Key).ConfigureAwait(false);
            var existence = await checkExistenceAsync(tenant, tenantConfig.Value, ct).ConfigureAwait(false);
            if (existence.Missing)
            {
                missing.Add(new MissingTenantDatabase(tenantConfig.Key, existence.Catalog));
            }
        }

        return missing;
    }

    private async Task createDbAsync(
        Tenant tenant,
        TenantDatabaseCreationExpressions config,
        bool applyDropExisting,
        CancellationToken ct = default
    )
    {
        var (missing, catalog, maintenanceDb) = await checkExistenceAsync(tenant, config, ct).ConfigureAwait(false);

        if (missing)
        {
            await CreateDbAsync(catalog, config, false, maintenanceDb, ct).ConfigureAwait(false);
            return;
        }

        if (config.DropExistingDatabase && applyDropExisting)
        {
            await CreateDbAsync(catalog, config, true, maintenanceDb, ct).ConfigureAwait(false);
        }
    }

    private async Task<(bool Missing, string Catalog, string? MaintenanceDb)> checkExistenceAsync(
        Tenant tenant,
        TenantDatabaseCreationExpressions config,
        CancellationToken ct
    )
    {
        var maintenanceDb = _maintenanceDbConnectionString;

        await using var t = tenant.Database.CreateConnection();
        var catalog = t.Database;

        // A caller-supplied maintenance data source already encodes where to connect, so only
        // fall back to deriving a 'postgres' maintenance string from the tenant connection when
        // neither a data source nor an explicit maintenance string was configured.
        if (maintenanceDb == null && _maintenanceDataSource == null)
        {
            var cstringBuilder = new NpgsqlConnectionStringBuilder(t.ConnectionString);
            cstringBuilder.Database = "postgres";
            if(cstringBuilder.Host?.Contains(',') == true)
                cstringBuilder.TargetSessionAttributes = "Read-Write";
            maintenanceDb = cstringBuilder.ToString();
        }

        var missing = config.CheckAgainstCatalog
            ? await IsNotInPgDatabase(catalog, maintenanceDb, ct).ConfigureAwait(false)
            : await cannotConnectDueToInvalidCatalog(t, ct).ConfigureAwait(false);

        return (missing, catalog, maintenanceDb);
    }

    private async Task<bool> IsNotInPgDatabase(string catalog, string? maintenanceDb, CancellationToken ct = default)
    {
        var connection = createMaintenanceConnection(maintenanceDb);
        await using var _ = connection.ConfigureAwait(false);
        await using var cmd = connection.CreateCommand("SELECT datname FROM pg_database where datname = @catalog");
        await using var __ = cmd.ConfigureAwait(false);
        cmd.AddNamedParameter("catalog", catalog);

        await connection.OpenAsync(ct).ConfigureAwait(false);

        try
        {
            var m = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return m == null;
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task<bool> cannotConnectDueToInvalidCatalog(NpgsqlConnection t, CancellationToken ct = default)
    {
        try
        {
            await t.OpenAsync(ct).ConfigureAwait(false);
            await t.CloseAsync().ConfigureAwait(false);
        }
        // INVALID CATALOG NAME (https://www.postgresql.org/docs/current/static/errcodes-appendix.html)
        catch (PostgresException e) when (e.SqlState == "3D000")
        {
            return true;
        }

        return false;
    }

    private async Task CreateDbAsync(
        string catalog,
        TenantDatabaseCreationExpressions config,
        bool dropExisting,
        string? maintenanceDb,
        CancellationToken ct = default
    )
    {

        if (dropExisting)
        {
            await dropCurrentDatabaseAsync(catalog, config, maintenanceDb, ct).ConfigureAwait(false);
        }

        await using var connection = createMaintenanceConnection(maintenanceDb);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        try
        {
            await using var create = connection.CreateCommand($"CREATE DATABASE \"{catalog}\" WITH" + config)
                .WithProvisioningTimeout(_provisioningCommandTimeout);
            await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            config.OnDbCreated?.Invoke(connection);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private async Task dropCurrentDatabaseAsync(string catalog, TenantDatabaseCreationExpressions config,
        string? maintenanceDb, CancellationToken ct)
    {
        await using var conn = createMaintenanceConnection(maintenanceDb);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        // Two commands, not one: sent together, PostgreSQL refuses the DROP with
        // "25001: DROP DATABASE cannot be executed within a pipeline"
        if (config.KillConnections)
        {
            await using var kill = conn.CreateCommand(
                    "SELECT pg_terminate_backend(pg_stat_activity.pid) FROM pg_stat_activity WHERE pg_stat_activity.datname = @catalog AND pid <> pg_backend_pid()")
                .WithProvisioningTimeout(_provisioningCommandTimeout);
            kill.AddNamedParameter("catalog", catalog);
            await kill.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var drop = conn.CreateCommand($"DROP DATABASE IF EXISTS \"{catalog}\"")
            .WithProvisioningTimeout(_provisioningCommandTimeout);
        await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await conn.CloseAsync().ConfigureAwait(false);
    }

    private sealed class TenantDatabaseCreationExpressions: ITenantDatabaseCreationExpressions
    {
        private readonly StringBuilder _createOptions = new();
        public bool DropExistingDatabase { get; private set; }
        public bool CheckAgainstCatalog { get; private set; }
        public bool KillConnections { get; private set; }
        public Action<NpgsqlConnection> OnDbCreated { get; private set; }

        public ITenantDatabaseCreationExpressions DropExisting(bool killConnections = false)
        {
            DropExistingDatabase = true;
            KillConnections = killConnections;
            return this;
        }

        public ITenantDatabaseCreationExpressions WithEncoding(string encoding)
        {
            _createOptions.Append($" ENCODING = '{encoding}'");
            return this;
        }

        public ITenantDatabaseCreationExpressions WithOwner(string owner)
        {
            _createOptions.Append($" OWNER = '{owner}'");
            return this;
        }

        public ITenantDatabaseCreationExpressions ConnectionLimit(int limit)
        {
            _createOptions.Append($" CONNECTION LIMIT = {limit}");
            return this;
        }

        public ITenantDatabaseCreationExpressions LcCollate(string lcCollate)
        {
            _createOptions.Append($" LC_COLLATE = '{lcCollate}'");
            return this;
        }

        public ITenantDatabaseCreationExpressions LcType(string lcType)
        {
            _createOptions.Append($" LC_CTYPE = '{lcType}'");
            return this;
        }

        public ITenantDatabaseCreationExpressions TableSpace(string tableSpace)
        {
            _createOptions.Append($" TABLESPACE  = {tableSpace}");
            return this;
        }

        public ITenantDatabaseCreationExpressions CheckAgainstPgDatabase()
        {
            CheckAgainstCatalog = true;
            return this;
        }

        public ITenantDatabaseCreationExpressions OnDatabaseCreated(Action<NpgsqlConnection> onDbCreated)
        {
            OnDbCreated = onDbCreated;
            return this;
        }

        public override string ToString()
        {
            return _createOptions.ToString();
        }
    }
}
