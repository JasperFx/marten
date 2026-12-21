using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core.Reflection;
using Npgsql;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace Marten.Testing.Harness
{
    /// <summary>
    /// xUnit class or collection fixture holding a named registry of lazily built
    /// <see cref="DocumentStore"/> instances, one per <see cref="StoreOptions"/> "profile".
    /// Use this when the same test methods need to run against multiple store
    /// configurations (append mode, stream identity, tenancy style...).
    ///
    /// Theories should be parameterized by profile key, never by store instance —
    /// xUnit serializes theory data and never disposes MemberData-provided objects,
    /// so stores passed through theory data leak. Keys in the theory data, stores
    /// in the fixture.
    /// </summary>
    /// <remarks>
    /// Each profile gets its own schema named <c>{prefix}_{key}_{ProcessId}</c> so
    /// concurrent runs of different assemblies or TFMs against the shared database
    /// never collide. The schema is dropped before the store is first built and
    /// again when the fixture is disposed. Data written by one test is visible to
    /// the next test on the same profile — tests needing pristine state should
    /// clean explicitly or use unique stream ids.
    /// </remarks>
    public abstract class MultiStoreFixture: IAsyncLifetime
    {
        private readonly string _schemaPrefix;
        private readonly Dictionary<string, Action<StoreOptions>> _profiles = new();
        private readonly Dictionary<string, DocumentStore> _stores = new();
        private readonly object _lock = new();

        /// <param name="schemaPrefix">
        /// Short, lowercase, letter-leading prefix unique to this fixture type.
        /// Keep it terse: the full schema name {prefix}_{key}_{pid} must stay
        /// under PostgreSQL's 63-byte identifier limit with room for Marten's
        /// table name suffixes.
        /// </param>
        protected MultiStoreFixture(string schemaPrefix)
        {
            _schemaPrefix = schemaPrefix;
        }

        /// <summary>
        /// Register a store profile under the given key. Call from the subclass
        /// constructor. The store is not built until <see cref="StoreFor"/> is
        /// first called with this key.
        /// </summary>
        protected void Profile(string key, Action<StoreOptions> configure)
        {
            _profiles.Add(key, configure);
        }

        public IReadOnlyCollection<string> ProfileKeys => _profiles.Keys;

        public string SchemaFor(string key)
        {
            return $"{_schemaPrefix}_{key.ToLowerInvariant().Sanitize()}_{Environment.ProcessId}";
        }

        public DocumentStore StoreFor(string key)
        {
            lock (_lock)
            {
                if (_stores.TryGetValue(key, out var existing))
                {
                    return existing;
                }

                if (!_profiles.TryGetValue(key, out var configure))
                {
                    throw new ArgumentOutOfRangeException(nameof(key),
                        $"No store profile '{key}' is registered. Known profiles: {string.Join(", ", _profiles.Keys)}");
                }

                var schemaName = SchemaFor(key);
                dropSchema(schemaName);

                var store = DocumentStore.For(opts =>
                {
                    opts.Connection(ConnectionSource.ConnectionString);
                    opts.AutoCreateSchemaObjects = AutoCreate.All;
                    opts.DatabaseSchemaName = schemaName;

                    configure(opts);
                });

                _stores.Add(key, store);
                return store;
            }
        }

        private static void dropSchema(string schemaName)
        {
            using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
            conn.Open();
            conn.CreateCommand($"drop schema if exists {schemaName} cascade").ExecuteNonQuery();
        }

        public ValueTask InitializeAsync()
        {
            return default;
        }

        public ValueTask DisposeAsync()
        {
            foreach (var key in _stores.Keys.ToArray())
            {
                _stores[key].Dispose();
                dropSchema(SchemaFor(key));
            }

            _stores.Clear();

            return default;
        }

        /// <summary>
        /// A short profile key built from the setting values a theory row varies, e.g.
        /// <c>KeyFor(EventAppendMode.Rich, TenancyStyle.Conjoined)</c> is <c>rich_conjoined</c>.
        /// Long enum names are abbreviated so that {prefix}_{key}_{pid} stays well under
        /// PostgreSQL's 63-byte identifier limit.
        /// </summary>
        public static string KeyFor(params object[] settings)
        {
            return string.Join("_", settings.Select(abbreviate));
        }

        private static string abbreviate(object setting)
        {
            return setting switch
            {
                null => "null",
                bool b => b ? "t" : "f",
                _ => setting.ToString() switch
                {
                    "QuickWithServerTimestamps" => "qwst",
                    "Conjoined" => "conj",
                    "AsGuid" => "guid",
                    "AsString" => "str",
                    "TagTables" => "tags",
                    var other => other!.ToLowerInvariant()
                }
            };
        }
    }

    /// <summary>
    /// Base for a test class whose theory rows each pick one of a
    /// <see cref="MultiStoreFixture"/>'s profiles, instead of building (and dropping the
    /// schema of) a brand-new store per row the way <see cref="OneOffConfigurationsContext"/>
    /// does. Call <see cref="UseProfile"/> where the old test called <c>StoreOptions(...)</c>;
    /// <see cref="theStore"/> and <see cref="theSession"/> then work as before.
    /// </summary>
    /// <remarks>
    /// The profile store is shared by every test in the class that picks the same profile, so
    /// data written by one test is visible to the next. Use unique stream ids and document ids,
    /// and clear a document type explicitly before a test that queries it unfiltered.
    /// </remarks>
    public abstract class MultiStoreContext<TFixture>: IClassFixture<TFixture>, IAsyncLifetime
        where TFixture : MultiStoreFixture
    {
        private DocumentStore _store;
        private IDocumentSession _session;
        protected readonly DisposableTracker Disposables = new();

        protected MultiStoreContext(TFixture fixture)
        {
            Fixture = fixture;
        }

        protected TFixture Fixture { get; }

        /// <summary>
        /// Select the store for a profile. Any session opened against the previous selection
        /// is disposed.
        /// </summary>
        protected DocumentStore UseProfile(string key)
        {
            if (_session != null)
            {
                _session.Dispose();
                Disposables.Remove(_session);
                _session = null;
            }

            _store = Fixture.StoreFor(key);
            return _store;
        }

        protected DocumentStore theStore =>
            _store ?? throw new InvalidOperationException("Call UseProfile(key) before using theStore");

        protected IDocumentSession theSession
        {
            get
            {
                if (_session == null)
                {
                    _session = theStore.LightweightSession();
                    Disposables.Add(_session);
                }

                return _session;
            }
        }

        public virtual ValueTask InitializeAsync() => default;

        public virtual ValueTask DisposeAsync()
        {
            // The stores belong to the fixture; only this test's sessions and extras go here
            Disposables.DisposeAll();
            return default;
        }
    }
}
