using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events.Daemon;
using Marten.Events.Daemon.HighWater;
using Marten.Internal;
using Marten.Schema;
using Marten.Schema.Identity.Sequences;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Table = Weasel.Postgresql.Tables.Table;

namespace Marten.Storage;

public partial class MartenDatabase: PostgresqlDatabase, IMartenDatabase, IProjectionDatabase, IAsyncDisposable
{
    private readonly StorageFeatures _features;

    private RuntimeSequences _sequences;

    // #5665: the same Hi-Lo feature, built but never applied, for the paths that only describe the
    // schema. See SequenceFeature below.
    private Lazy<SequenceFactory> _sequenceFeature;

    private ILogger? _logger;

    // #5269: resolved once from this database's own connection string. Lazy rather than eager because it
    // is only consulted when the store-wide CommandTimeout was left alone, and a store can have hundreds
    // of shard databases that never serve a session.
    private readonly Lazy<int?> _configuredCommandTimeout;

    public MartenDatabase(
        StoreOptions options,
        NpgsqlDataSource npgsqlDataSource,
        string identifier
        // #4874: flow the data-source ownership into the Weasel base (weasel#345/#346) so the inherited
        // async PostgresqlDatabase.DisposeAsync() also skips disposing a caller-owned NpgsqlDataSource —
        // the sync MartenDatabase.Dispose() below was already guarded by #4903, but the async path was not.
    ): this(options, npgsqlDataSource, identifier, options.OwnsPrimaryDataSource)
    {
    }

    /// <param name="ownsDataSource">
    ///     False for a data source that something else disposes, such as one the store's
    ///     <see cref="StoreOptions.NpgsqlDataSourceFactory" /> caches and hands to other databases too.
    /// </param>
    internal MartenDatabase(
        StoreOptions options,
        NpgsqlDataSource npgsqlDataSource,
        string identifier,
        bool ownsDataSource
    ): base(options, options.AutoCreateSchemaObjects, options.Advanced.Migrator, identifier, npgsqlDataSource,
        ownsDataSource)
    {
        _features = options.Storage;
        Options = options;

        _configuredCommandTimeout = new Lazy<int?>(() => ReadCommandTimeoutFrom(npgsqlDataSource));

        // #4863: EVERY database of the store — not just DefaultTenancy's single database —
        // must hydrate the Marten-managed tenant partition state from its OWN
        // mt_tenant_partitions registry before migrations run against it. Without this,
        // a table created lazily on a shard by a fresh store instance was created
        // partitioned with zero partitions and every write failed with 23514.
        // (Options.TenantPartitions is always set before any MartenDatabase exists:
        // at config time for sharded tenancy, in StoreOptions.Validate() otherwise.)
        if (options.TenantPartitions != null)
        {
            AddInitializer(new TenantPartitionsDatabaseInitializer(this, options.TenantPartitions.Partitions));
        }

        resetSequences();

        Providers = options.Providers;


        Tracker = new ShardStateTracker(options.LogFactory?.CreateLogger<MartenDatabase>() ?? options.DotNetLogger ??
            NullLogger<MartenDatabase>.Instance);

        // Subscribe before any downstream observer (daemon, CritterWatch) so the
        // Skipped state's SkippedEventsCount is populated in-place before they see it.
        Tracker.Subscribe(new SkippedEventsCountObserver());
    }

    public StoreOptions Options { get; }

    /// <summary>
    ///     #5229: the logger this database writes its own diagnostics to. Resolved on first use rather
    ///     than in the constructor, because <see cref="StoreOptions.DotNetLogger" /> can still be assigned
    ///     after the databases are built, and every current caller is a cold path well after that.
    /// </summary>
    internal ILogger Logger => _logger ??= Options.LogFactory?.CreateLogger<MartenDatabase>()
        ?? Options.DotNetLogger
        ?? NullLogger<MartenDatabase>.Instance;

    // #4500-family dedupe: IProjectionDatabase contract for the lifted JasperFx.Events
    // projection distributors. Identifier comes from the Weasel DatabaseBase; the URI is
    // the canonical descriptor URI used for telemetry — never hit on the daemon hot path.
    Uri IProjectionDatabase.DatabaseUri => Describe().DatabaseUri();

    public ISequences Sequences => _sequences.Value;

    /// <inheritdoc />
    public IFeatureSchema SequenceFeature => _sequenceFeature.Value;

    public IProviderGraph Providers { get; }

    /// <inheritdoc />
    public int? ConfiguredCommandTimeout => _configuredCommandTimeout.Value;

    /// <summary>
    ///     #5269: pull an explicitly configured <c>Command Timeout</c> out of this database's own connection
    ///     string. Returns null when the string does not name one, so the caller falls back to the store-wide
    ///     value rather than to Npgsql's 30 second default.
    /// </summary>
    private static int? ReadCommandTimeoutFrom(NpgsqlDataSource? dataSource)
    {
        if (dataSource?.ConnectionString is not { } connectionString) return null;

        try
        {
            // The UNTYPED builder deliberately: it keeps exactly the keys the string actually contains,
            // whereas NpgsqlConnectionStringBuilder reports every keyword it knows about and hands back
            // Npgsql's own default of 30 for a string that never mentioned a timeout. "Unspecified" has to
            // stay distinguishable from "deliberately 30", or the store-wide default becomes unreachable.
            var raw = new DbConnectionStringBuilder { ConnectionString = connectionString };

            if (!raw.TryGetValue("Command Timeout", out var value) &&
                !raw.TryGetValue("CommandTimeout", out value))
            {
                return null;
            }

            return int.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var seconds) && seconds > 0
                ? seconds
                : null;
        }
        catch (Exception)
        {
            // A connection string Marten cannot parse is not this method's problem to report -- it will
            // fail loudly at connection time with a far better message.
            return null;
        }
    }

    /// <summary>
    ///     Set the minimum sequence number for a Hilo sequence for a specific document type
    ///     to the specified floor. Useful for migrating data between databases
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="floor"></param>
    public Task ResetHiloSequenceFloor<T>(long floor)
    {
        var sequence = Sequences.SequenceFor(typeof(T));
        return sequence.SetFloor(floor);
    }

    public async Task<IReadOnlyList<DbObjectName>> DocumentTables()
    {
        var tables = await SchemaTables().ConfigureAwait(false);
        return tables.Where(x => x.Name.StartsWith(SchemaConstants.TablePrefix)).ToList();
    }

    public async Task<IReadOnlyList<DbObjectName>> Functions()
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync().ConfigureAwait(false);

        var schemaNames = AllSchemaNames();

        return await conn.ExistingFunctionsAsync("mt_%", schemaNames).ConfigureAwait(false);
    }

    public async Task<Table> ExistingTableFor(Type type)
    {
        var mapping = _features.MappingFor(type).As<DocumentMapping>();
        var expected = mapping.Schema.Table;

        await using var conn = CreateConnection();
        await conn.OpenAsync().ConfigureAwait(false);

        return await expected.FetchExistingAsync(conn).ConfigureAwait(false);
    }


    public override IFeatureSchema[] BuildFeatureSchemas()
    {
        markTenantPartitionScope();
        return Options.Storage.AllActiveFeatures(this).ToArray();
    }

    /// <summary>
    /// #4863/#4855: stamp the ambient "database being migrated" scope for
    /// <see cref="Marten.Schema.DatabaseScopedTenantPartitions"/>. Weasel's DatabaseBase calls
    /// <c>BuildFeatureSchemas()</c> / <c>FindFeature()</c> synchronously at the head of every
    /// migration operation on this database, and AsyncLocal writes from a synchronous callee flow
    /// onward through the rest of that operation — so the partition manager's expected set can be
    /// resolved per database even from Weasel internals that have no database parameter.
    /// </summary>
    private void markTenantPartitionScope()
    {
        if (Options.TenantPartitions != null && !ReferenceEquals(TenantPartitionDatabaseScope.Current, this))
        {
            TenantPartitionDatabaseScope.Current = this;
        }
    }

    public void Dispose()
    {
        // #6354: before the data source, which does not close a connection that is still rented to a LISTEN
        disposeListenWakeups();

        // #4874: never dispose a data source the caller owns (supplied via Connection(NpgsqlDataSource)
        // / UseNpgsqlDataSource). Disposing it aborts every connection rented from it — fatal when the
        // caller shares one across stores or a running daemon still holds connections. OwnsDataSource is
        // the Weasel base flag we set from Options.OwnsPrimaryDataSource in the constructor, so the sync
        // and async (base DisposeAsync) teardown paths read the exact same ownership signal.
        if (OwnsDataSource)
        {
            DataSource?.Dispose();
        }

        ((IDisposable)Tracker)?.Dispose();
    }

    // #4874: DocumentStore.DisposeAsync() disposes the tenancy through JasperFx's MaybeDisposeAllAsync,
    // which prefers IAsyncDisposable. Before this, MartenDatabase only exposed the inherited
    // PostgresqlDatabase.DisposeAsync() (which disposes the data source but not Marten's tracker), and no
    // tenancy implemented IAsyncDisposable — so async store teardown always fell back to the synchronous
    // Dispose() chain and blocked on NpgsqlDataSource.Dispose(). Re-implement IAsyncDisposable here so the
    // async path releases the tracker AND runs the base's OwnsDataSource-aware async data-source disposal
    // (weasel#346), matching Dispose() above.
    public new async ValueTask DisposeAsync()
    {
        // #6354: before the data source, which does not close a connection that is still rented to a LISTEN
        disposeListenWakeups();

        ((IDisposable)Tracker)?.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    public override DatabaseDescriptor Describe()
    {
        var described = base.Describe();

        // marten#6477: DatabaseDescriptor.ServerKey (JasperFx 3.39) is the host plus Port, so two databases on one host
        // but on different ports count as different servers for build-slot limits and Wolverine's placement. Port is
        // init-only and Weasel does not set it yet, so the descriptor Weasel built is copied with the port added.
        var descriptor = new DatabaseDescriptor
        {
            Engine = described.Engine,
            ServerName = described.ServerName,
            Port = PortFor(DataSource.ConnectionString),
            DatabaseName = described.DatabaseName,
            Subject = described.Subject,
            Identifier = described.Identifier,
            SubjectUri = described.SubjectUri,
            SchemaOrNamespace = described.SchemaOrNamespace
        };
        descriptor.TenantIds.AddRange(described.TenantIds);

        // #6297: an immutable snapshot (weasel#941), so a tenant resolved while this runs (#6245) can't tear the copy
        foreach (var tenantId in TenantIdsSnapshot)
        {
            descriptor.TenantIds.Fill(tenantId);
        }

        descriptor.SubjectUri = MartenSystemPart.MartenStoreUri;
        if (descriptor.SchemaOrNamespace.IsEmpty())
        {
            descriptor.SchemaOrNamespace = Options?.DatabaseSchemaName ?? "public";
        }

        return descriptor;
    }

    /// <summary>
    ///     The port of the server a PostgreSQL connection string points at: the inline port of its first host
    ///     (<c>Host=db1:5433,db2</c>), otherwise its <c>Port</c>, which Npgsql defaults to 5432.
    /// </summary>
    internal static int? PortFor(string? connectionString)
    {
        if (connectionString.IsEmpty()) return null;

        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            var firstHost = (builder.Host ?? string.Empty).Split(',')[0].Trim();

            // An inline port: "[::1]:5433" for an IPv6 literal, "db1:5433" otherwise. A bare IPv6 literal has
            // several colons and no port.
            var portText = firstHost.StartsWith('[')
                ? firstHost.IndexOf("]:", StringComparison.Ordinal) is var close and > 0 ? firstHost[(close + 2)..] : null
                : firstHost.Count(c => c == ':') == 1 ? firstHost[(firstHost.IndexOf(':') + 1)..] : null;

            if (portText != null && int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var inline))
            {
                return inline;
            }

            return builder.Port;
        }
        catch (Exception)
        {
            // Only feeds the descriptor, so a connection string Npgsql cannot parse leaves the port unknown
            return null;
        }
    }

    public override void ResetSchemaExistenceChecks()
    {
        base.ResetSchemaExistenceChecks();
        resetSequences();
    }

    public override IFeatureSchema FindFeature(Type featureType)
    {
        markTenantPartitionScope();
        return _features.FindFeature(featureType);
    }

    private void resetSequences()
    {
        // The runtime seam. Reading this hands out sequences that are about to be advanced against
        // mt_get_next_hi, so the storage has to be there — there is no later point at which an id
        // assignment could ask for it.
        _sequences = new RuntimeSequences(() =>
        {
            var sequences = new SequenceFactory(Options, this);

            // #5969: genuinely synchronous, because the caller usually is. The first id a session.Store()
            // assigns lands here, on whatever thread the application stored from, while every other storing
            // thread waits on RuntimeSequences' lock for it. This used to block on Weasel's asynchronous
            // migration, which needed a free thread-pool thread to finish, and under a burst of synchronous
            // writers there was none: the whole process stalled until the pool injected more threads.
            // Nothing here needs another thread to complete, so the wait is a few round trips long.
            // With AutoCreate.None it does nothing at all, as the asynchronous version effectively did.
            SynchronousFeatureMigration.Apply(CreateConnection, Migrator, AutoCreate, MigrationLogger, sequences);

            return sequences;
        });

        // #5665: the schema-management seam. Identical objects, no apply. A SequenceFactory's
        // IFeatureSchema half is derived entirely from StoreOptions, so this describes exactly what
        // the applying instance above would — it just never touches the database to do it.
        _sequenceFeature = new Lazy<SequenceFactory>(() => new SequenceFactory(Options, this));
    }

    /// <summary>
    ///     #5784: the runtime <see cref="Sequences" />, built once and shared exactly as the
    ///     <see cref="Lazy{T}" /> it replaces was, except that a failed build is not kept. Lazy's default
    ///     mode caches a factory exception for good, so a first id allocation that ran into an outage made
    ///     every later allocation rethrow that same exception long after the database came back.
    /// </summary>
    /// <remarks>
    ///     Builds still run one at a time and only a successful one is published, so there is never more
    ///     than one <see cref="SequenceFactory" /> per database (per reset). A caller that queued behind an
    ///     attempt which then failed gets that attempt's failure, as it would have from Lazy, instead of
    ///     starting another connection timeout of its own. Only a call that starts after a failure retries.
    /// </remarks>
    private sealed class RuntimeSequences
    {
        private readonly Func<SequenceFactory> _build;
        private readonly Lock _locker = new();
        private SequenceFactory? _value;
        private int _failures;
        private ExceptionDispatchInfo? _lastFailure;

        public RuntimeSequences(Func<SequenceFactory> build)
        {
            _build = build;
        }

        public SequenceFactory Value => Volatile.Read(ref _value) ?? build();

        private SequenceFactory build()
        {
            var failuresBeforeWaiting = Volatile.Read(ref _failures);

            lock (_locker)
            {
                if (_value != null) return _value;

                if (_failures != failuresBeforeWaiting)
                {
                    _lastFailure!.Throw();
                }

                try
                {
                    var value = _build();
                    Volatile.Write(ref _value, value);
                    return value;
                }
                catch (Exception e)
                {
                    _lastFailure = ExceptionDispatchInfo.Capture(e);
                    Volatile.Write(ref _failures, _failures + 1);
                    throw;
                }
            }
        }
    }
}
