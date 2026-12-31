using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten.Events;
using Marten.Events.Daemon;
using Marten.Events.Daemon.Internals;
using Marten.Services;
using Marten.Services.BatchQuerying;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;

namespace Marten.Testing.Harness;

/// <summary>
/// Marten's implementation of the cross-store event sourcing compliance seam, closing it over
/// Marten's <c>IEventStore&lt;IDocumentOperations, IQuerySession&gt;</c> session pair.
/// </summary>
public partial class MartenComplianceFixture: EventStoreComplianceFixture<IDocumentOperations, IQuerySession>
{
    private readonly List<object> _disposables = new();
    private DocumentStore _store = null!;

    public DocumentStore Store => _store;

    /// <summary>
    /// #5383 part 5 — true once the suite asked for tenant databases, which is what admits this
    /// fixture to <c>DatabasePerTenantExplorerCompliance</c> and <c>ShardedTenancyExplorerCompliance</c>.
    /// </summary>
    /// <remarks>
    /// Derived from the config rather than hardcoded: the same fixture type serves every suite, and
    /// declaring true unconditionally would make the isolation facts pass VACUOUSLY on the
    /// single-database configurations — the exact failure the arms exist to catch, and what their own
    /// remarks warn about.
    /// </remarks>
    public override bool SupportsMultipleDatabases => _tenantDatabases.Count > 0;

    /// <summary>
    /// jasperfx#1488: MultiDatabaseTenancyCompliance's query-across facts, through Advanced.QueryAcrossAllDatabasesAsync.
    /// </summary>
    public override bool SupportsQueryAcrossAllDatabases => true;

    public override Task<IReadOnlyList<T>> QueryAcrossAllDatabasesAsync<T>(
        Func<JasperFx.Events.Documents.IDocumentReadOperations, string, CancellationToken, Task<IReadOnlyList<T>>> query,
        int maxParallelism, string[]? tenantIds, CancellationToken token)
    {
        Func<IQuerySession, Storage.IMartenDatabase, CancellationToken, Task<IReadOnlyList<T>>> adapted =
            (session, database, ct) => query(session, database.Identifier, ct);

        return tenantIds == null
            ? _store.Advanced.QueryAcrossAllDatabasesAsync(adapted, maxParallelism, token)
            : _store.Advanced.QueryAcrossAllDatabasesAsync(adapted, maxParallelism, token, tenantIds);
    }

    /// <summary>
    /// #5517 / jasperfx#898. Marten has the switch — <c>Advanced.DefaultTenantUsageEnabled</c>, which
    /// database-per-tenant tenancy flips on its own — so
    /// <c>with_the_default_tenant_disabled_every_read_route_is_reachable_through_a_tenant_scope</c>
    /// runs rather than skips. BuildStoreAsync replays
    /// <c>ComplianceStoreConfig.DisableDefaultTenantUsage</c> to make it true of the store.
    /// </summary>
    /// <remarks>
    /// The fact is mostly about REACHABILITY, not the refusal: it walks a tenant session,
    /// OpenReadOnlyEventStore(tenantId), EventQuery.TenantId and QueryStreamStates(tenantId) before
    /// asserting the tenant-less refusal last. The tenant-scoped read-only overload it needs is #5513,
    /// which is why this gate could not be flipped before that landed.
    /// </remarks>
    public override bool SupportsDisablingDefaultTenant => true;

    /// <summary>
    /// jasperfx#1079 (marten#5768). <c>IEventStore.QueryStreamStatesForAllTenants()</c> reads every tenant's
    /// <c>mt_streams</c> rows through an AllowAnyTenant session, so it works with the default tenant disabled,
    /// and <c>QueryStreamStates</c> fills <c>StreamState.TenantId</c> from the row's <c>tenant_id</c>.
    /// </summary>
    public override bool SupportsAllTenantStreamStates => true;

    /// <summary>
    /// jasperfx#1150. <c>MartenDatabase.FetchFirstEventTimestampsAfterAsync</c> answers every position in one
    /// batched round trip, each an <c>order by seq_id limit 1</c> seek over <c>mt_events</c>.
    /// </summary>
    public override bool SupportsPendingEventAges => true;

    /// <summary>
    /// jasperfx#1312 (marten#6206). <c>MartenDatabase.CountEventsInRangesAsync</c> answers every range in one
    /// batched round trip, each a <c>count(*)</c> over a seq_id range of <c>mt_events</c>.
    /// </summary>
    public override bool SupportsEventRangeCounts => true;

    /// <summary>
    /// jasperfx#1316 (marten#6209). A lost boundary's <c>DcbConcurrencyException</c> names the tags of the query whose
    /// <c>mt_dcb_tag_version</c> rows moved, and, read after the save rolls back, the first event that moved them.
    /// </summary>
    public override bool SupportsDcbConflictDetails => true;

    /// <summary>
    /// jasperfx#1318 (marten#6210). <c>EventQuery.IncludeTags</c> and <c>QueryByTagsAsync(query, includeTags: true)</c>
    /// read every tag of the returned events through <c>EventTagHydrator</c>, one query per page.
    /// </summary>
    public override bool SupportsReadingEventTags => true;

    /// <summary>
    /// jasperfx#1317. <c>MartenDatabase.FetchTagValuesAsync</c>: a keyset range of the tag table's primary key, or the
    /// tag's key in the hstore column.
    /// </summary>
    public override bool SupportsTagValueListing => true;

    /// <summary>
    /// jasperfx#1322 (marten#6214). <c>IEventStore.RebuildSingleStreamAsync</c> forwards to
    /// <c>Advanced.RebuildSingleStreamAsync&lt;T&gt;</c>, after checking the contract's refusals.
    /// </summary>
    public override bool SupportsSingleStreamRebuild => true;

    /// <summary>
    /// jasperfx#1282 (marten#6152). <c>RegisteredAggregateTypes()</c> answers from <c>ProjectionGraph.AllAggregateTypes()</c>,
    /// and <c>MartenDatabase.FetchAggregateStreamStatsAsync</c> groups <c>mt_streams</c> by its <c>type</c> column in one
    /// round trip, never reading <c>mt_events</c>.
    /// </summary>
    public override bool SupportsAggregateStreamStats => true;

    /// <summary>
    /// jasperfx#1343 (marten#6225). <c>opts.Events.TagWith</c> / <c>TagEventsBy</c> are the shared
    /// <c>EventRegistry</c> rules, applied wherever Marten builds an event by <c>EventRegistry.ApplyEventTags</c>.
    /// </summary>
    public override bool SupportsTagRules => true;

    /// <summary>
    /// jasperfx#1342 (marten#6225). <c>[DcbTag]</c> members, applied with the explicit tags and the rules in
    /// <c>EventRegistry.ApplyEventTags</c>, which <c>EventGraph.BuildEvent</c> calls for new data and built events alike.
    /// </summary>
    public override bool SupportsSharedTagSources => true;

    /// <summary>
    /// jasperfx#1349 (marten#6235). <c>EventRegistry.DiscoverTagTypesFrom</c>, which <c>EventGraph.Initialize</c> runs
    /// over the store's projections; Marten turns <c>AutoDiscoverTagTypes</c> on by default.
    /// </summary>
    public override bool SupportsTagTypeDiscovery => true;

    /// <summary>
    /// jasperfx#1350 (marten#6235). A query session's <c>Events</c> is Marten's <c>QueryEventStore</c>, which implements
    /// the tag queries the shared <c>IQueryEventStore</c> declares, so the default <c>OpenQuerySession</c> and
    /// <c>QueryEventsFor</c> serve.
    /// </summary>
    public override bool SupportsTagQueriesThroughQuerySession => true;

    /// <summary>
    /// jasperfx#1359 (marten#6247). <c>AddMartenAsyncDaemonHealthCheck</c> registers the shared
    /// <see cref="ProjectionLagHealthCheck" />.
    /// </summary>
    public override bool SupportsProjectionLagHealthCheck => true;

    /// <summary>
    /// jasperfx#1419. Marten's DCB boundary is the shared <c>EventBoundary&lt;T&gt;</c> (<c>FetchForWritingByTagsHandler</c>),
    /// which routes by stream-identity tags, and the store validates them through <c>ProjectionGraph.AssertValidity</c>
    /// when it is built.
    /// </summary>
    public override bool SupportsStreamIdentityTags => true;

    /// <summary>
    /// jasperfx#1451. <see cref="Marten.Events.EventGraph" /> overrides <c>KnownEventTypes()</c> with its own event
    /// mappings, so the tag type of a <c>[DcbTag]</c> member on an event registered with <c>AddEventType</c> is found.
    /// </summary>
    public override bool SupportsDcbTagMemberDiscovery => true;

    /// <summary>
    /// #6341 (jasperfx#1453, jasperfx#1457). Marten stores DateOnly tag values: a <c>date</c> column in tag tables, and
    /// TagValueCodec's yyyy-MM-dd wherever the value is text (HStore), whatever the culture or the session's DateStyle.
    /// </summary>
    public override bool SupportsDateOnlyTags => true;

    /// <summary>
    /// jasperfx#1420. <c>Marten.Events.Projections.SingleTagProjection</c> in both identity forms, and
    /// <c>Snapshot&lt;T&gt;()</c> of an <c>[AggregateByTag]</c> document.
    /// </summary>
    public override bool SupportsSingleTagProjections => true;

    /// <summary>
    /// jasperfx#1420. <c>Advanced.RebuildSingleTagAsync&lt;T&gt;</c>, which <c>IEventStore.RebuildSingleTagAsync</c> forwards to.
    /// <c>SupportsIdentityLessTagDocuments</c> stays false: every Marten document needs an identity member.
    /// </summary>
    public override bool SupportsSingleTagRebuild => true;

    /// <summary>
    /// jasperfx#1454 (marten#6362). <c>EventGraph.Build&lt;TDoc&gt;</c> asks <c>BoundaryAggregates.IsBoundaryAggregate</c>
    /// whether a DCB fetch's aggregate is a boundary aggregate, so one the source generator inferred from its use (no
    /// <c>[BoundaryAggregate]</c>) is fetched by its <c>string</c>-keyed evolver.
    /// </summary>
    public override bool SupportsInferredBoundaryAggregates => true;

    /// <summary>
    /// jasperfx#1359 (marten#6247). The registration <c>AddMartenAsyncDaemonHealthCheck</c> itself adds, read back from
    /// the health check options, so the suite runs exactly what an application registers. Each call is a new
    /// registration with its own tracker.
    /// </summary>
    public override HealthCheckRegistration ProjectionLagHealthCheckRegistration(
        ProjectionLagHealthCheckSettings settings)
    {
        var services = new ServiceCollection();
        services.AddHealthChecks().AddMartenAsyncDaemonHealthCheck(settings.MaxEventLag, settings.MaxSameLagTime);

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single();
    }

    /// <summary>
    /// #5383 part 5 — the database a tenant's data lives in, through Marten's own tenancy rather than
    /// a test-local map, so the suite exercises the resolution the product ships.
    /// </summary>
    public override async ValueTask<IEventDatabase> DatabaseForTenantAsync(string tenantId)
        => (IEventDatabase)await _store.Options.Tenancy.FindOrCreateDatabase(tenantId).ConfigureAwait(false);

    private readonly Dictionary<string, string> _tenantDatabases = new();

    /// <summary>
    /// The database a shared compliance suite's <paramref name="databaseName"/> stands for in this test process.
    /// The two MultiDatabaseTenancyCompliance classes ask for the same <c>compliance_mdt_*</c> databases, and each
    /// drops them once it has run. CI runs the suite in several worker processes, each with a main database of its
    /// own on one server, so a class in one worker dropped the databases the class in another was using
    /// ("database compliance_mdt_red does not exist"). These therefore end in a hash of the worker's main database.
    /// Not in its name: PostgreSQL cuts an identifier off after 63 characters, and the local gate's lane databases
    /// are long enough to lose the part that tells one lane from another. Every other name is returned as it is:
    /// nothing drops those databases.
    /// </summary>
    public static string DatabaseForThisWorker(string databaseName)
    {
        if (!databaseName.StartsWith("compliance_mdt_", StringComparison.Ordinal)) return databaseName;

        var main = new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString).Database;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(main ?? string.Empty));
        return $"{databaseName}_{Convert.ToHexString(hash, 0, 5)}".ToLowerInvariant();
    }

    protected override async Task BuildStoreAsync(ComplianceStoreConfig config)
    {
        var options = new StoreOptions();

        // #5383 part 5 — a tenant-to-database map turns this into a MULTI-DATABASE store, and which
        // tenancy model it wants is derivable rather than a second flag: two tenants naming the same
        // database is sharding (a pool of databases with tenants co-located), and one database each is
        // database-per-tenant. The two arms differ on exactly that, so reading it off the map keeps the
        // fixture honest about which store it built.
        _tenantDatabases.Clear();
        foreach (var (tenantId, databaseName) in config.TenantDatabases)
        {
            _tenantDatabases[tenantId] = DatabaseForThisWorker(databaseName);
        }

        if (_tenantDatabases.Count > 0)
        {
            await configureTenantDatabasesAsync(options, config).ConfigureAwait(false);
        }
        else
        {
            options.Connection(connectionStringFor(config));
        }
        options.AutoCreateSchemaObjects = AutoCreate.All;
        options.DisableNpgsqlLogging = true;
        options.NameDataLength = 100;
        options.DatabaseSchemaName = (config.SchemaName ?? "compliance").ToLowerInvariant();

        // #6364: the daemon looks for new events every 100ms when idle (50ms when busy) instead of every second
        // (250ms). Many facts append, then wait for non-stale data, and with the defaults each of those waits sat
        // out an idle poll: two thirds of the parked-identity suites' time. A shorter poll changes when the
        // daemon looks, never what it does: gap skipping still waits out StaleSequenceThreshold, untouched here.
        options.Projections.SlowPollingTime = TimeSpan.FromMilliseconds(100);
        options.Projections.FastPollingTime = TimeSpan.FromMilliseconds(50);

        if (config.MaxConcurrentRebuildsPerDatabase.HasValue)
        {
            options.Projections.MaxConcurrentRebuildsPerDatabase = config.MaxConcurrentRebuildsPerDatabase;
        }

        if (config.StreamIdentity.HasValue)
        {
            options.Events.StreamIdentity = config.StreamIdentity.Value;
        }

        // Each flag is replayed both ways, so the store captures exactly what the config asks for whatever
        // Marten's default is (off, as in Marten 9, since #6144). The user_name column is
        // what the jasperfx#737 EventQueryCompliance suite's user-name filter facts need.
        options.Events.MetadataConfig.CorrelationIdEnabled = config.EnableCorrelationTracking;
        options.Events.MetadataConfig.CausationIdEnabled = config.EnableCorrelationTracking;
        options.Events.MetadataConfig.UserNameEnabled = config.EnableUserNameTracking;
        options.Events.MetadataConfig.HeadersEnabled = config.EnableHeaders;

        // jasperfx#1472: EventSkippingCompliance
        options.Events.EnableEventSkippingInProjectionsOrSubscriptions = config.EnableEventSkipping;

        // jasperfx#1467 / jasperfx#1468: the fixture axes, see MartenComplianceFixture.Axes.cs
        applyAxisOptions(options, config);

        // jasperfx#1525: the identity map for aggregates axis. Only turned on, so a suite that leaves it off runs on
        // Marten's own default
        if (config.UseIdentityMapForAggregates)
        {
            options.Events.UseIdentityMapForAggregates = true;
        }

        // jasperfx#1534: the conjoined facts of MultiDatabaseTenancyCompliance
        if (config.AllDocumentsConjoined)
        {
            options.Policies.AllDocumentsAreMultiTenanted();
        }

        // jasperfx#1532: the daemon runs in this process, as Solo, so the high-water health check judges this store's
        // marks the way it does an application's. Nothing here starts a daemon on its own: there is no host.
        options.Projections.AsyncMode = DaemonMode.Solo;

        if (config.ConjoinedEventTenancy)
        {
            options.Events.TenancyStyle = JasperFx.MultiTenancy.TenancyStyle.Conjoined;

            // #5343: conjoined EVENTS are not enough on their own once the configuration also
            // registers a snapshot. Marten refuses to build a store whose events are Conjoined but
            // whose projected aggregate document is Single ("Tenancy storage style mismatch"), and
            // that is Marten telling the truth rather than being fussy -- a per-tenant event slice
            // folded into a single-tenanted document would silently merge tenants in the read model.
            // Every earlier conjoined suite registered no projection, so this pairing first appears
            // with NaturalKeyCompliance's tenanted configuration.
            options.Policies.AllDocumentsAreMultiTenanted();
        }

        // #5517 / jasperfx#898. Marten's own switch, which database-per-tenant tenancy also flips
        // automatically (StoreOptions.cs:1122/1147). Paired with the SupportsDisablingDefaultTenant
        // gate above; the gate without this replay would leave the fact asserting a refusal that never
        // happens.
        if (config.DisableDefaultTenantUsage)
        {
            options.Advanced.DefaultTenantUsageEnabled = false;
        }

        // jasperfx#893, and load-bearing as of jasperfx#905. The suite hands its listener to the
        // config and then asserts on what the listener saw, so a fixture that never installs one
        // makes every commit-listener fact vacuous rather than failing: "no phantom deletion was
        // reported" is trivially true of a store that reports nothing at all. 2.75.1 added the
        // control half that turns that silence into a failure, which is how this gap surfaced.
        // DI registration (services.AddSingleton<IDocumentCommitListener>) is the path a real
        // application uses; this store is hand-built with no container, so the adapter Marten would
        // have wrapped it in is applied directly.
        foreach (var listener in config.CommitListeners)
        {
            options.Listeners.Add(new DocumentCommitListenerAdapter(listener));
        }

        // #5887: the DCB append condition facts race saves against each other, and a retried
        // deadlock (40P01) commits about a second later -- with the default write retry on, those
        // facts cannot tell a save that queued for a lock from one that deadlocked.
        if (config.DisableWriteRetries)
        {
            options.ConfigureWritePolly(_ => { });
        }

        // jasperfx#1470. On by default since Marten 10 (#5763), so this only ever turns it on, and a suite that
        // leaves the flag false runs on Marten's own default.
        if (config.EnableExtendedProgressionTracking)
        {
            options.Events.EnableExtendedProgressionTracking = true;
        }

        // marten#6519: off by default, so no other suite gets its tables and its trigger
        options.Projections.EnableSwitchover = config.ProjectionSwitchovers;

        // jasperfx#1478: the shared fast daemon -- a half-second shard heartbeat, 100 ms / 50 ms high-water polls
        UseComplianceDaemonTimings(options.Projections);

        config.ApplyTo(new MartenComplianceRegistrar(options));

        // #5540: a daemon from an earlier configuration holds the store it was built from, so it has to be
        // stopped before that store is replaced -- otherwise it keeps polling the same schema against a
        // store nothing else is using, and the next fact's data disappears under it.
        await stopRunningDaemonsAsync().ConfigureAwait(false);

        _store = new DocumentStore(options);
        _disposables.Add(_store);

        // Sharded tenancy assigns tenants to shards through the store, so it can only happen once the
        // store exists. Explicit assignment, never the hash distribution: the sharded arm's whole point
        // is that acme and globex are CO-LOCATED, and letting an assigner place them would make the
        // isolation facts depend on where it happened to put them.
        if (_shardAssignments.Count > 0)
        {
            foreach (var (tenantId, shard) in _shardAssignments)
            {
                await _store.Advanced.AddTenantToShardAsync(tenantId, shard, CancellationToken.None).ConfigureAwait(false);
            }
        }

        // Marten builds schema lazily, but the compliance suites clean between tests and some
        // of that cleaning is DDL-aware -- get the tables in place up front.
        // #6364: through AppliedSchemas, which skips an apply this process already made to an unchanged schema.
        // A multi-database store applies to every tenant database, so it always applies.
        if (_tenantDatabases.Count > 0)
        {
            await _store.Storage.ApplyAllConfiguredChangesToDatabaseAsync().ConfigureAwait(false);
        }
        else
        {
            await AppliedSchemas.ApplyAsync(_store).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     #6364. Skips <c>ApplyAllConfiguredChangesToDatabaseAsync</c> when this process already applied the
    ///     same configured schema to the same database AND the schema has not changed since.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The compliance suites rebuild the store for almost every fact: a suite's facts reconfigure, and the
    ///         next fact's configuration is a different delegate again. Each rebuild applied the whole schema, and
    ///         on a schema that is already in place that apply is nothing but Weasel reading the catalog back to
    ///         find no difference -- about half a second, roughly a thousand times per run of the compliance
    ///         namespace, which was two thirds of its time.
    ///     </para>
    ///     <para>
    ///         Both halves of the key are needed. The configured DDL tells two configurations that share a schema
    ///         name apart. The catalog digest, read after every apply and compared before every skip, catches
    ///         whatever changed the schema in between: another configuration applying over the same schema name
    ///         (a different <c>mt_quick_append</c>, say), the coordinator suite's hosted store, or anything that
    ///         dropped a table. Any difference, and the apply runs as before. Weasel's own opt-in fingerprint
    ///         stamp is not used here: it remembers every fingerprint it applied, so going from A to B and back to
    ///         A would skip A's apply over B's functions.
    ///     </para>
    ///     <para>
    ///         A skipped apply leaves the store as an apply would: every feature is marked checked, which is what
    ///         Weasel does after an apply that found no difference.
    ///     </para>
    /// </remarks>
    private static class AppliedSchemas
    {
        private static readonly Dictionary<string, (string Ddl, string Catalog)> _applied = new();
        private static readonly SemaphoreSlim _lock = new(1, 1);

        public static async Task ApplyAsync(DocumentStore store)
        {
            var schemas = store.Storage.AllSchemaNames().Distinct().Order(StringComparer.Ordinal).ToArray();
            await using var probe = store.Storage.Database.CreateConnection();
            var key = probe.ConnectionString + "|" + string.Join(",", schemas);
            var ddl = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(store.Storage.ToDatabaseScript())));

            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_applied.TryGetValue(key, out var last) && last.Ddl == ddl
                    && last.Catalog == await catalogDigestAsync(store, schemas).ConfigureAwait(false))
                {
                    ((Marten.Storage.MartenDatabase)store.Storage.Database).MarkAllFeaturesAsChecked();
                    return;
                }

                _applied.Remove(key);
                await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync().ConfigureAwait(false);
                _applied[key] = (ddl, await catalogDigestAsync(store, schemas).ConfigureAwait(false));
            }
            finally
            {
                _lock.Release();
            }
        }

        // Everything an apply creates or alters in the store's schemas: relations and partition bounds, columns
        // with their types, nullability and defaults, indexes, constraints, function bodies, triggers, types,
        // views, and the installed extensions.
        private const string CatalogDigestSql = """
            with s as (select oid, nspname from pg_namespace where nspname = any($1))
            select md5(coalesce(string_agg(item, E'\n' order by item), '')) from (
              select 'n ' || nspname from s
              union all
              select 'r ' || s.nspname || '.' || c.relname || ' ' || c.relkind::text || ' ' || coalesce(pg_get_expr(c.relpartbound, c.oid), '')
                from pg_class c join s on c.relnamespace = s.oid
              union all
              select 'a ' || s.nspname || '.' || c.relname || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod)
                     || ' ' || a.attnotnull::text || ' ' || coalesce(pg_get_expr(d.adbin, d.adrelid), '')
                from pg_attribute a
                join pg_class c on a.attrelid = c.oid
                join s on c.relnamespace = s.oid
                left join pg_attrdef d on d.adrelid = a.attrelid and d.adnum = a.attnum
                where a.attnum > 0 and not a.attisdropped
              union all
              select 'i ' || pg_get_indexdef(i.indexrelid)
                from pg_index i join pg_class c on i.indexrelid = c.oid join s on c.relnamespace = s.oid
              union all
              select 'k ' || s.nspname || '.' || t.relname || '.' || k.conname || ' ' || pg_get_constraintdef(k.oid)
                from pg_constraint k join pg_class t on k.conrelid = t.oid join s on t.relnamespace = s.oid
              union all
              select 'f ' || s.nspname || '.' || p.proname || ' ' || md5(pg_get_functiondef(p.oid))
                from pg_proc p join s on p.pronamespace = s.oid where p.prokind in ('f', 'p')
              union all
              select 't ' || pg_get_triggerdef(tg.oid)
                from pg_trigger tg join pg_class c on tg.tgrelid = c.oid join s on c.relnamespace = s.oid
                where not tg.tgisinternal
              union all
              select 'y ' || s.nspname || '.' || ty.typname || ' ' || ty.typtype::text
                from pg_type ty join s on ty.typnamespace = s.oid
              union all
              select 'v ' || s.nspname || '.' || c.relname || ' ' || pg_get_viewdef(c.oid)
                from pg_class c join s on c.relnamespace = s.oid where c.relkind in ('v', 'm')
              union all
              select 'x ' || extname || ' ' || extversion from pg_extension
            ) items(item)
            """;

        private static async Task<string> catalogDigestAsync(DocumentStore store, string[] schemas)
        {
            await using var conn = store.Storage.Database.CreateConnection();
            await conn.OpenAsync().ConfigureAwait(false);
            await using var command = new NpgsqlCommand(CatalogDigestSql, conn);
            command.Parameters.Add(new NpgsqlParameter { Value = schemas });
            return (string)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
        }
    }

    private readonly Dictionary<string, string> _shardAssignments = new();

    /// <summary>
    /// #5383 part 5 — build the physical databases the suite's tenant map names, then point Marten at
    /// them with the tenancy model that map implies.
    /// </summary>
    private async Task configureTenantDatabasesAsync(StoreOptions options, ComplianceStoreConfig config)
    {
        _shardAssignments.Clear();

        var connectionStrings = new Dictionary<string, string>();
        // #6023: creating a database takes longer than the short test timeout on a busy server
        await using (var conn = new NpgsqlConnection(ConnectionSource.AdminConnectionString))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            foreach (var databaseName in _tenantDatabases.Values.Distinct())
            {
                if (!await conn.DatabaseExists(databaseName).ConfigureAwait(false))
                {
                    await new DatabaseSpecification().BuildDatabase(conn, databaseName).ConfigureAwait(false);
                }

                connectionStrings[databaseName] = new NpgsqlConnectionStringBuilder(ConnectionSource.ComplianceConnectionString)
                {
                    Database = databaseName
                }.ConnectionString;
            }
        }

        var coLocated = _tenantDatabases.GroupBy(x => x.Value).Any(g => g.Count() > 1);
        if (coLocated)
        {
            // Several tenants share a database: that is sharded tenancy, and its events must be
            // conjoined or the tenants in one shard cannot be told apart at all.
            options.MultiTenantedWithShardedDatabases(x =>
            {
                x.ConnectionString = ConnectionSource.ComplianceConnectionString;

                // marten#6477: a shard registry per configuration. One shared registry kept the shards of every
                // co-located configuration, so the databases MultiDatabaseTenancyCompliance's conjoined facts drop
                // after their class stayed registered, and the sharded explorer suite failed opening them.
                x.SchemaName = (config.SchemaName ?? "compliance").ToLowerInvariant() + "_shards";
                foreach (var (databaseName, connectionString) in connectionStrings)
                {
                    x.AddDatabase(databaseName, connectionString);
                }
            });

            foreach (var (tenantId, databaseName) in _tenantDatabases)
            {
                _shardAssignments[tenantId] = databaseName;
            }
        }
        else if (config.TenantDatabasesThroughAMasterTable)
        {
            // jasperfx#1562: the master-table tenancy axis, see MartenComplianceFixture.Jfx343.cs
            configureMasterTableTenancy(options, config, connectionStrings);
        }
        else
        {
            options.MultiTenantedDatabases(x =>
            {
                foreach (var (tenantId, databaseName) in _tenantDatabases)
                {
                    x.AddSingleTenantDatabase(connectionStrings[databaseName], tenantId);
                }
            });
        }
    }

    private static string connectionStringFor(ComplianceStoreConfig config)
    {
        if (!config.MaxPoolSize.HasValue)
        {
            return ConnectionSource.ComplianceConnectionString;
        }

        return new NpgsqlConnectionStringBuilder(ConnectionSource.ComplianceConnectionString)
        {
            MaxPoolSize = config.MaxPoolSize.Value
        }.ConnectionString;
    }

    public override IDocumentOperations OpenSession() => _store.LightweightSession();

    /// <summary>
    ///     Marten switches tenants on an open session through <c>IDocumentOperations.ForTenant</c>, which
    ///     returns an <c>ITenantOperations</c> sharing the parent's unit of work. The session is not an
    ///     <c>ITenantedQuerySession&lt;IDocumentOperations&gt;</c> (only the query side is), hence the override.
    /// </summary>
    public override bool SupportsSessionTenantSwitching => true;

    public override IDocumentOperations ForTenant(IDocumentOperations session, string tenantId)
        => session.ForTenant(tenantId);

    /// <summary>
    ///     Held open by a session on this fixture's own connection and transaction, via
    ///     <c>SessionOptions.ForTransaction</c>, so the row is written by the store's own append SQL
    ///     (the quick-append function, which allocates the sequence number) and committed only when the
    ///     returned handle is disposed.
    /// </summary>
    public override bool SupportsHoldingAnAppendOpen => true;

    public override async Task<IAsyncDisposable> HoldAppendOpenAsync(Guid streamId, object @event,
        CancellationToken token)
    {
        var connection = _store.Storage.Database.CreateConnection();
        try
        {
            await connection.OpenAsync(token).ConfigureAwait(false);
            var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            var session = _store.LightweightSession(SessionOptions.ForTransaction(transaction));

            session.Events.StartStream(streamId, @event);
            await session.SaveChangesAsync(token).ConfigureAwait(false);

            return new HeldAppend(connection, transaction, session);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class HeldAppend(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IDocumentSession session): IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.CommitAsync().ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
            await transaction.DisposeAsync().ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    // No shared JasperFx interface declares SaveChangesAsync -- in Marten it lives on
    // IDocumentSession, which every session handed out by OpenSession() actually is.
    public override Task SaveChangesAsync(IDocumentOperations session, CancellationToken token)
        => ((IDocumentSession)session).SaveChangesAsync(token);

    /// <summary>
    ///     marten#6071: Marten's <c>LoadAsync</c> returns a soft-deleted document, so a load by id here does too, and
    ///     the suites ask <see cref="IsSoftDeletedAsync{T}" /> whether it came back flagged deleted (jasperfx#1227,
    ///     jasperfx#1232).
    /// </summary>
    public override bool LoadExcludesSoftDeletedDocuments => false;

    public override Task<T?> LoadDocumentAsync<T>(IQuerySession session, object id, CancellationToken token)
        where T : class
        => loadAsync<T>(session, id, token);

    private static Task<T?> loadAsync<T>(IQuerySession session, object id, CancellationToken token) where T : class
        => id switch
        {
            Guid guidId => session.LoadAsync<T>(guidId, token),
            int intId => session.LoadAsync<T>(intId, token),
            long longId => session.LoadAsync<T>(longId, token),
            string stringId => session.LoadAsync<T>(stringId, token),

            // #6341 / jasperfx#1458: a document keyed by a raw DateOnly, which the object overload loads
            DateOnly => session.LoadAsync<T>(id, token),

            // marten#6003: a strong-typed identifier, which Marten's object overload unwraps
            _ when JasperFx.Core.Reflection.StrongTypedIdResolver.TryResolve(id.GetType(), out _,
                    JasperFx.Core.Reflection.StrongTypedIdStyle.AnyType)
                => session.LoadAsync<T>(id, token),
            _ => throw new ArgumentOutOfRangeException(nameof(id),
                $"Marten cannot load documents by an identity of type {id.GetType().FullName}")
        };

    /// <summary>
    ///     jasperfx#1227: the document's own soft-delete metadata, <c>mt_deleted</c>.
    /// </summary>
    public override async Task<bool> IsSoftDeletedAsync<T>(IQuerySession session, object id, CancellationToken token)
    {
        var document = await loadAsync<T>(session, id, token).ConfigureAwait(false);
        if (document == null) return false;

        return (await session.MetadataForAsync(document, token).ConfigureAwait(false))?.Deleted == true;
    }

    public override void StoreDocument<T>(IDocumentOperations session, T document) => session.Store(document);

    public override JasperFx.Events.IEventStoreOperations EventsFor(IDocumentOperations session) => session.Events;

    // Session-scoped correlation/causation is shared behavior that no shared interface declares:
    // in Marten the pair hangs off IQuerySession, which every session from OpenSession() is.
    public override string? CorrelationIdFor(IDocumentOperations session) => ((IQuerySession)session).CorrelationId;

    public override string? CausationIdFor(IDocumentOperations session) => ((IQuerySession)session).CausationId;

    public override void SetCorrelationId(IDocumentOperations session, string? correlationId)
        => ((IQuerySession)session).CorrelationId = correlationId;

    // Same seam shape as SetCorrelationId: Marten hangs the user-name metadata off the session
    // as LastModifiedBy, which stamps the user_name column on appended events when
    // MetadataConfig.UserNameEnabled is on (see ComplianceStoreConfig.EnableUserNameTracking).
    public override void SetUserName(IDocumentOperations session, string? userName)
        => ((IDocumentSession)session).LastModifiedBy = userName;

    public override IEventStore EventStore => _store;

    public override IEnumerable<Type> AllAggregateTypes() => _store.Options.Projections.AllAggregateTypes();

    public override IComplianceBatch CreateBatch(IQuerySession session)
        => new MartenComplianceBatch(session.CreateBatchQuery());

    /// <summary>jasperfx#1466: <see cref="MartenComplianceBatch" /> implements the batched aggregate fetches.</summary>
    public override bool SupportsBatchedAggregateFetching => true;

    public override IEventRegistry Registry => _store.Options.EventGraph;

    public override async Task CleanEventDataAsync()
    {
        await _store.Advanced.Clean.DeleteAllEventDataAsync().ConfigureAwait(false);
        // GH-6396: this leaves the managed tenant registry (mt_tenant_partitions) alone, so the tenants a
        // partitioned store registered in ConfigureAsync stay registered across cleans
        await _store.Advanced.Clean.DeleteAllDocumentsAsync().ConfigureAwait(false);
        await forgetGenerationsAsync().ConfigureAwait(false);
    }

    /// <summary>
    ///     #5540. Stops whatever daemon this fixture started last before starting another, rather than only
    ///     collecting it for teardown.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This was a real defect, and #5540's new fact is what exposed it. Daemons used to accumulate:
    ///         each call built one, dropped it in <c>_disposables</c>, and left it RUNNING until the fixture
    ///         was torn down at the end of the class. Two facts in the same suite that each start a daemon
    ///         therefore overlapped — the earlier one still polling the same schema while the later one's
    ///         <c>CleanEventDataAsync</c> wiped data underneath it and its assertions ran.
    ///     </para>
    ///     <para>
    ///         <c>StreamArchivingCompliance</c> is the first suite with TWO daemon-starting facts, so it is
    ///         the first place this could bite. It presented as a load-dependent failure of the new fact's
    ///         CONTROL assertions on one CI lane only (net9/Newtonsoft failed, net10/STJ passed, and the fact
    ///         passed 10/10 in isolation) — which is what a race between two daemons looks like, since which
    ///         fact runs first is not fixed.
    ///     </para>
    ///     <para>
    ///         Stopping is not the same as disposing, which is why collecting them was not enough:
    ///         <c>IProjectionDaemon.StopAllAsync</c> is what releases the shard agents and their advisory
    ///         locks. They stay in <c>_disposables</c> as well so teardown still disposes them.
    ///     </para>
    /// </remarks>
    public override async Task<IProjectionDaemon> StartDaemonAsync()
    {
        await stopRunningDaemonsAsync().ConfigureAwait(false);

        var daemon = await _store.BuildProjectionDaemonAsync().ConfigureAwait(false);
        _disposables.Add(daemon);
        _daemons.Add(daemon);

        await daemon.StartAllAsync().ConfigureAwait(false);

        return daemon;
    }

    private readonly List<IProjectionDaemon> _daemons = new();

    private async Task stopRunningDaemonsAsync()
    {
        foreach (var daemon in _daemons)
        {
            try
            {
                await daemon.StopAllAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A daemon whose store has already been replaced can fault on the way down. It is on its
                // way out either way, and failing here would mask the fact that actually matters.
            }
        }

        _daemons.Clear();
    }

    public override Task WaitForNonStaleProjectionDataAsync(TimeSpan timeout)
        => _store.WaitForNonStaleProjectionDataAsync(timeout);

    // A flat table is not a document, so there is no supported Marten read path for its rows. The
    // schema comes from the store rather than the caller so the compliance suite never has to spell
    // a qualified name, and the reader is deliberately untyped: the suite asserts values, not the
    // Npgsql types they arrive as.
    public override async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryTableAsync(
        string tableName, CancellationToken token)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();

        await using var conn = _store.Storage.Database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        await using var command = conn.CreateCommand();
        command.CommandText =
            $"select * from {_store.Options.DatabaseSchemaName}.{tableName}";

        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = await reader.IsDBNullAsync(i, token).ConfigureAwait(false)
                    ? null
                    : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    // IEventDataMasking is shared (lifted in jasperfx#635), but the entry point that hands one out
    // is not: Marten spells it on IDocumentStore.Advanced, Polecat on its own, and the two share no
    // interface. This member is the whole of that gap.
    public override Task ApplyEventDataMaskingAsync(
        Action<JasperFx.Events.Protected.IEventDataMasking> configure, CancellationToken token)
        => _store.Advanced.ApplyEventDataMasking(configure, token);

    // ---------------------------------------------------------------------------------------
    // JasperFx 2.64.0 compliance wave (marten#5343). Everything below is either a seam member
    // with a throwing default in the shared fixture, or the capability flag that gates it.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    ///     jasperfx#755. Marten translates the HasTag marker by matching the declaring type in its LINQ
    ///     parser, so the predicate has to be built here where Marten's own extension is in scope; a
    ///     lambda written in the shared source would carry the wrong MethodInfo and never be recognized.
    ///     Deliberately does not validate the tag type -- an unregistered tag must throw at query
    ///     translation, which is the behavior the suite pins.
    /// </summary>
    public override Expression<Func<IEvent, bool>> HasTagFilter<TTag>(TTag value)
        => e => e.HasTag(value);

    /// <summary>
    ///     The single-Where contract is load-bearing rather than incidental: the HasTag facts assert
    ///     that a tag predicate composes with ordinary event predicates inside ONE predicate tree,
    ///     which two chained Where() calls would not exercise.
    /// </summary>
    public override async Task<IReadOnlyList<IEvent>> QueryRawEventsAsync(IQuerySession session,
        Expression<Func<IEvent, bool>> filter, CancellationToken token)
        => await session.Events.QueryAllRawEvents().Where(filter).ToListAsync(token).ConfigureAwait(false);

    public override bool SupportsHasTagLinqPredicates => true;

    /// <summary>
    ///     jasperfx#754. Marten's AggregateToAsync / AggregateToManyAsync ride on QueryAllRawEvents(),
    ///     which returns IMartenQueryable and so is deliberately outside the shared IQueryEventStore
    ///     contract -- hence the seam. Both members apply the optional predicate in a single Where()
    ///     and then hand off to Marten's own terminator; no ordering and no paging, so this cannot
    ///     grow into pinning Marten's operator set.
    /// </summary>
    public override Task<T?> AggregateEventsToAsync<T>(IQuerySession session,
        Expression<Func<IEvent, bool>>? filter, T? initialState, CancellationToken token)
        where T : class
    {
        var queryable = session.Events.QueryAllRawEvents();

        return filter == null
            ? queryable.AggregateToAsync(initialState, token)
            : queryable.Where(filter).AggregateToAsync(initialState, token);
    }

    /// <inheritdoc cref="AggregateEventsToAsync{T}" />
    public override Task<IReadOnlyList<T>> AggregateEventsToManyAsync<T>(IQuerySession session,
        Expression<Func<IEvent, bool>>? filter, CancellationToken token)
        where T : class
    {
        var queryable = session.Events.QueryAllRawEvents();

        return filter == null
            ? queryable.AggregateToManyAsync<T>(token)
            : queryable.Where(filter).AggregateToManyAsync<T>(token);
    }

    public override bool SupportsAggregateToLinqOperators => true;

    /// <summary>
    ///     jasperfx#764 (#4788). Marten maintains an mt_natural_key_X lookup table per aggregate
    ///     carrying a [NaturalKey], written by the auto-registered NaturalKeyProjection, and resolves
    ///     the FetchForWriting / FetchForExclusiveWriting / FetchLatest triple through it.
    /// </summary>
    public override bool SupportsNaturalKeys => true;

    /// <summary>
    ///     Keys declared with [MappedNaturalKey&lt;T&gt;] or [NaturalKey(SourceProjection = ...)] read the
    ///     source projection's lookup table, so an async aggregate is fetchable by natural key.
    /// </summary>
    public override bool SupportsMappedNaturalKeys => true;

    /// <summary>
    ///     jasperfx#762. Both plan types ship on Marten (Marten.FetchStreamStatePlan /
    ///     Marten.FetchStreamPlan), each implementing IQueryPlan&lt;T&gt; and IBatchQueryPlan&lt;T&gt;
    ///     so the same instance can run standalone or inside a batch.
    /// </summary>
    public override bool SupportsStreamQueryPlans => true;

    public override async Task<StreamState?> FetchStreamStateByPlanAsync(
        IQuerySession session, object streamIdentity, bool batched, CancellationToken token)
    {
        var plan = streamIdentity switch
        {
            Guid streamId => new FetchStreamStatePlan(streamId),
            string streamKey => new FetchStreamStatePlan(streamKey),
            _ => throw new ArgumentOutOfRangeException(nameof(streamIdentity),
                $"Marten streams are identified by Guid or string, not {streamIdentity.GetType().FullName}")
        };

        if (!batched)
        {
            return await session.QueryByPlanAsync(plan, token).ConfigureAwait(false);
        }

        // The batched path composes its SQL separately from the standalone one, which is exactly
        // why the suite runs every fact both ways.
        var batch = session.CreateBatchQuery();
        var result = batch.QueryByPlan(plan);
        await batch.Execute(token).ConfigureAwait(false);

        return await result.ConfigureAwait(false);
    }

    /// <inheritdoc cref="FetchStreamStateByPlanAsync" />
    public override async Task<IReadOnlyList<IEvent>> FetchStreamByPlanAsync(
        IQuerySession session, object streamIdentity, long version, bool batched, CancellationToken token)
    {
        var plan = streamIdentity switch
        {
            Guid streamId => new FetchStreamPlan(streamId, version),
            string streamKey => new FetchStreamPlan(streamKey, version),
            _ => throw new ArgumentOutOfRangeException(nameof(streamIdentity),
                $"Marten streams are identified by Guid or string, not {streamIdentity.GetType().FullName}")
        };

        if (!batched)
        {
            return await session.QueryByPlanAsync(plan, token).ConfigureAwait(false);
        }

        var batch = session.CreateBatchQuery();
        var result = batch.QueryByPlan(plan);
        await batch.Execute(token).ConfigureAwait(false);

        return await result.ConfigureAwait(false);
    }

    /// <summary>
    ///     jasperfx#769. A forward, never a re-implementation -- the suite is testing Marten's own
    ///     advertised entry point as much as the shared harness behind it, so inlining the three
    ///     lines Advanced.EventProjectionScenario runs would pass every fact while that entry point
    ///     was missing or wired to the wrong store.
    /// </summary>
    public override Task RunProjectionScenarioAsync(
        Action<JasperFx.Events.TestSupport.ProjectionScenario<IDocumentOperations, IQuerySession>> configure,
        CancellationToken token)
        => _store.Advanced.EventProjectionScenario(scenario => configure(scenario), token);

    /// <summary>
    ///     For the one fact the run entry point structurally cannot reach: a scenario's steps are
    ///     consumed by its first run, so proving a second run fails loudly rather than passing as a
    ///     silent no-op needs a handle on the instance, and the entry point above constructs one and
    ///     throws it away.
    /// </summary>
    public override JasperFx.Events.TestSupport.ProjectionScenario<IDocumentOperations, IQuerySession>
        CreateProjectionScenario()
        => new Marten.Events.TestSupport.ProjectionScenario(_store);

    public override bool SupportsProjectionScenario => true;

    /// <summary>
    ///     PostgreSQL is an MVCC snapshot reader: a second connection reading a row the first
    ///     connection's open transaction is mid-write sees the pre-write snapshot and returns
    ///     immediately rather than blocking on a lock. That is precisely the property this flag is
    ///     asking about, so the before-commit probe cannot deadlock against the hook holding the
    ///     commit open.
    /// </summary>
    public override bool SupportsCommitVisibilityProbe => true;

    public override bool SupportsSubscriptionEventFilters => true;

    /// <summary>
    ///     jasperfx#763. Marten has a real message outbox seam -- Events.MessageOutbox, defaulted to
    ///     NulloMessageOutbox and replaced by the Wolverine integration -- and routes a projection's
    ///     published side effects through it, so the outbox facts run rather than skip.
    /// </summary>
    public override bool SupportsMessageOutbox => true;

    /// <summary>
    ///     jasperfx#809 (#5740). <c>MartenDatabase</c> implements the persisted projection start-floor seam
    ///     over <c>mt_event_projection_floors</c>, a table no data reset touches, so
    ///     <c>ProjectionFloorCompliance</c> runs rather than skips -- and
    ///     <c>AsyncOptions.SubscribeFromFirstRun()</c> works on Marten.
    /// </summary>
    public override bool SupportsProjectionFloors => true;

    /// <summary>
    ///     jasperfx#1215 / #1222. <c>MartenDatabase</c> keeps the event-range marks in
    ///     <c>mt_event_range_marks</c>, which, like the floors, no rebuild or data reset touches.
    /// </summary>
    public override bool SupportsEventRangeMarks => true;

    /// <summary>
    ///     jasperfx#1215. <c>IEventStore.RewriteStoredEventsAsync</c> runs Marten's stored-event rewriter with the
    ///     page's cursor written in the page's own transaction, and the registrar forwards named transforms.
    /// </summary>
    public override bool SupportsEventRewrites => true;

    /// <summary>
    ///     jasperfx#732. Marten's documented registration -- AddMarten(...).AddAsyncDaemon(...) --
    ///     is what has to be under test here, not a hand-built daemon, because the gap this suite
    ///     exists to close (fisher#138) was a store that produced no reachable IProjectionCoordinator
    ///     from its documented DI registration while passing all 37 other suites.
    /// </summary>
    public override bool SupportsAncillaryCoordinators => true;

    /// <summary>
    ///     Resolves MARTEN's IProjectionCoordinator&lt;T&gt;, not the shared one. AddMartenStore&lt;T&gt;
    ///     registers the singleton against Marten.Events.Daemon.Coordination.IProjectionCoordinator&lt;T&gt;
    ///     only; that interface derives from the JasperFx one, so the shared seam is satisfied, and
    ///     resolving the product's own marker-typed service is exactly the per-product asymmetry this
    ///     seam exists to absorb.
    /// </summary>
    public override IProjectionCoordinator AncillaryCoordinatorFrom(IServiceProvider services)
        => services
            .GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator<IComplianceAncillaryStore>>();

    protected override Task<IComplianceCoordinatorHost<IDocumentOperations>> StartCoordinatorHostAsync(
        ComplianceStoreConfig config, bool includeAncillaryStore)
        => StartCoordinatorHostAsync(config,
            new ComplianceCoordinatorHostOptions { IncludeAncillaryStore = includeAncillaryStore });

    /// <summary>
    ///     jasperfx#1493. Every coordinator host goes through here: the mode is handed to AddAsyncDaemon exactly as an
    ///     application would, a repeated registration calls AddAsyncDaemon a second time on each store, and a fast
    ///     loop shortens the coordinator's own timings on top of the usual compliance ones.
    /// </summary>
    protected override async Task<IComplianceCoordinatorHost<IDocumentOperations>> StartCoordinatorHostAsync(
        ComplianceStoreConfig config, ComplianceCoordinatorHostOptions hostOptions)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();

        // jasperfx#1493: the suite's log capture, added the way an application adds its own provider
        if (hostOptions.LoggerProvider != null)
        {
            builder.Logging.AddProvider(hostOptions.LoggerProvider);
        }

        var schemaName = (config.SchemaName ?? "compliance").ToLowerInvariant();

        void configure(StoreOptions options, string schema)
        {
            options.Connection(connectionStringFor(config));
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.DisableNpgsqlLogging = true;
            options.NameDataLength = 100;
            options.DatabaseSchemaName = schema;

            if (config.StreamIdentity.HasValue)
            {
                options.Events.StreamIdentity = config.StreamIdentity.Value;
            }

            ComplianceDaemonTimings.Apply(options.Projections);
            if (hostOptions.FastCoordinatorLoop)
            {
                ComplianceDaemonTimings.ApplyCoordinatorTimings(options.Projections);
            }

            config.ApplyTo(new MartenComplianceRegistrar(options));
        }

        // The same database AND the same schema as the fixture's own store, so the per-test
        // CleanEventDataAsync isolation covers the hosted store too.
        var marten = builder.Services.AddMarten(options => configure(options, schemaName))
            .AddAsyncDaemon(hostOptions.Mode);

        if (hostOptions.RegisterDaemonTwice)
        {
            marten.AddAsyncDaemon(hostOptions.Mode);
        }

        // The hosted store has a container, so the listeners go in the way an application registers
        // them and Marten does its own adapting. See the note in BuildStoreAsync.
        foreach (var listener in config.CommitListeners)
        {
            builder.Services.AddSingleton(listener);
        }

        if (hostOptions.IncludeAncillaryStore)
        {
            // Only ever registered for the ancillary facts. Load-bearing that it is NOT
            // registered otherwise: the suite asserts the hosted-service walk finds EXACTLY one
            // coordinator, so a second store on the default host would fail every core fact.
            // jasperfx#1493: the suite's configuration is replayed onto it too, so its coordinator
            // has the suite's projections to run.
            var ancillary = builder.Services
                .AddMartenStore<IComplianceAncillaryStore>(options => configure(options, schemaName + "_ancillary"))
                .AddAsyncDaemon(hostOptions.Mode);

            if (hostOptions.RegisterDaemonTwice)
            {
                ancillary.AddAsyncDaemon(hostOptions.Mode);
            }
        }

        var host = builder.Build();
        await host.StartAsync().ConfigureAwait(false);

        return new MartenCoordinatorHost(host);
    }

    /// <summary>
    ///     The marker type for the ancillary store in the coordinator suite. A fixture-local type
    ///     because every product constrains ancillary markers to its own store interface, so only
    ///     the fixture can name one.
    /// </summary>
    public interface IComplianceAncillaryStore: IDocumentStore;

    private sealed class MartenCoordinatorHost: IComplianceCoordinatorHost<IDocumentOperations>
    {
        private readonly IHost _host;

        public MartenCoordinatorHost(IHost host)
        {
            _host = host;
        }

        public IServiceProvider Services => _host.Services;

        public IDocumentOperations OpenSession()
            => _host.Services.GetRequiredService<IDocumentStore>().LightweightSession();

        /// <summary>
        ///     jasperfx#818 (#5392). The hosted store as IEventStore -- the one store in the suite set
        ///     with a genuinely discoverable running daemon, which is what makes the daemon-visible half
        ///     of ProjectionStatusCompliance testable at all. The fixture's own store is built by hand
        ///     and registers no coordinator, so asking it what state its shards are in can only ever
        ///     answer "no daemon here", which is the case Unknown describes.
        ///
        ///     Cannot be resolved generically from <see cref="Services" />: no store registers itself as
        ///     IEventStore under that name for a suite to find -- Marten registers IDocumentStore, and
        ///     AddMarten's IEventStore registration is an adapter over it.
        /// </summary>
        public JasperFx.Events.IEventStore EventStore
            => (JasperFx.Events.IEventStore)_host.Services.GetRequiredService<IDocumentStore>();

        /// <summary>
        ///     jasperfx#1493. A session on the hosted ancillary store, which hands out the same session types as
        ///     the primary one.
        /// </summary>
        public IDocumentOperations OpenAncillarySession()
            => _host.Services.GetRequiredService<IComplianceAncillaryStore>().LightweightSession();

        public async ValueTask DisposeAsync()
        {
            // IHost.Dispose alone does not call StopAsync, and an abandoned daemon host leaks
            // agents into the next test.
            await _host.StopAsync().ConfigureAwait(false);
            _host.Dispose();
        }
    }

    /// <summary>
    ///     jasperfx#752/#757. Left FALSE deliberately, and this is a real divergence rather than
    ///     unfinished work on this branch. Marten has had event upcasting since v5, but it is
    ///     Marten's OWN implementation: registrations hang off IEventStoreOptions.Upcast and the read
    ///     path routes through EventMapping.IsUpcastTarget, not through the shared
    ///     JasperFx.Events.Upcasting.EventRegistry.Upcasters registry the suite asserts on, and
    ///     Marten implements neither IUpcastPayload nor anything else in that namespace. The shared
    ///     contract was deliberately specified ahead of any store implementing it, so the suite is
    ///     enrolled here skipping wholesale -- which keeps it compiling and running -- and the flag
    ///     flips in the node that moves Marten's read path onto the shared registry.
    /// </summary>
    /// <summary>
    ///     #5541 / jasperfx#924. Marten selects <c>last_updated</c> in every variant of
    ///     <c>ProjectionProgressStatement</c> and hydrates it onto <c>ShardState.LastUpdated</c>, and its
    ///     high-water detector now restamps the <c>HighWaterMark</c> row on an idle cycle, so both facts run.
    /// </summary>
    /// <remarks>
    ///     The second fact — <c>the_high_water_rows_last_updated_moves_on_an_idle_daemon</c> — is the one that
    ///     needed a product change rather than a column in a select list. Before #5541 an idle
    ///     <c>persistDetectedMarkAsync</c> returned without issuing any SQL, so the row's stamp froze at the
    ///     last real mark advance and the column was useless as a liveness signal on exactly the store you
    ///     most want to ask about.
    /// </remarks>
    public override bool SupportsProgressionLastUpdated => true;

    /// <summary>
    ///     #5540 / jasperfx#917. Marten's <c>CompositeProjection.Add(IProjectionSource, stage)</c> takes an
    ///     already-constructed projection, which the composite builder adapter below now forwards to, so
    ///     <c>StreamArchivingCompliance</c>'s async phantom-deletion fact runs rather than skipping.
    /// </summary>
    /// <remarks>
    ///     The gate is not belt-and-braces: the shared <c>IComplianceCompositeBuilder.Add</c> ships with a
    ///     THROWING default, and composites are assembled during store <em>construction</em>, so an ungated
    ///     fact would fail on the default rather than skip. Flipping this without the adapter below would
    ///     therefore break the whole configuration, not just the one fact.
    /// </remarks>
    public override bool SupportsAddingProjectionsToComposites => true;

    /// <summary>
    ///     jasperfx#1571: a composite's members have a slice index table each, created, torn down and rewound with it.
    /// </summary>
    public override bool SupportsSliceIndexOnCompositeMembers => true;

    public override bool SupportsUpcasting => false;

    /// <summary>
    ///     #6367: Marten's masking pass reads archived events too, so the archived facts of EventDataMaskingCompliance
    ///     run. Upcasting above stays off: Marten's upcasters are its own, not the shared JasperFx.Events.Upcasting
    ///     registry that UpcastingCompliance asserts on.
    /// </summary>
    public override bool SupportsMaskingArchivedEvents => true;

    /// <summary>
    ///     marten#5476: <c>IEventStoreOperations.UnArchiveStream</c> calls <c>mt_unarchive_stream</c>, the
    ///     reverse of <c>mt_archive_stream</c>, so the unarchive facts of <c>StreamArchivingCompliance</c> run.
    ///     Since JasperFx 3.3.0 (jasperfx#1186) the members are on the shared <c>IEventStoreOperations</c> and the
    ///     suite calls them through <c>EventsFor(session)</c>, so the old fixture hook is no longer overridden.
    /// </summary>
    public override bool SupportsUnarchiveStream => true;

    /// <summary>
    ///     marten#5673: IEventStoreOperations.TombstoneStream is implemented by DeleteStreamOperation,
    ///     the hard delete of a stream, its events and their DCB tag rows.
    /// </summary>
    public override bool SupportsTombstoneStream => true;

    /// <summary>
    ///     marten#6071 (jasperfx#1201): the store reads one stream's events for a per-identity re-fold
    ///     (<c>LoadEventsForIdentityRebuildAsync</c>), its projection storage hard deletes by id, and an empty
    ///     range <c>(C, C]</c> records progression through the same floor-checked update as any other batch.
    /// </summary>
    public override bool SupportsIdentityRebuild => true;

    /// <summary>
    ///     marten#6071: the registrar's <c>SoftDeleted&lt;TDoc&gt;()</c> is <c>Schema.For&lt;TDoc&gt;().SoftDeleted()</c>.
    /// </summary>
    public override bool SupportsSoftDeletedProjectionDocuments => true;

    /// <summary>
    ///     marten#6003: the parked table (<c>mt_parked_identities</c>) and its batch operations, the parked-identity
    ///     reads on <c>MartenDatabase</c>, and every identity source a multi-stream projection can park through: stream,
    ///     DCB tag, slice index and scan.
    /// </summary>
    public override bool SupportsParkedIdentities => true;

    /// <summary>
    ///     marten#6003: an event body is made unreadable by replacing its stored JSON with a string, which no event
    ///     type deserializes from. The daemon's loader and the per-identity loader both read it through the event
    ///     storage, which reports the row's stream and tenant with the failure.
    /// </summary>
    public override bool SupportsUnreadableEvents => true;

    public override async Task MakeEventUnreadableAsync(long sequence)
    {
        await using var conn = _store.Storage.Database.CreateConnection();
        await conn.OpenAsync().ConfigureAwait(false);
        try
        {
            await using var command = conn.CreateCommand();
            command.CommandText =
                $"update {_store.Options.Events.DatabaseSchemaName}.mt_events set data = '\"unreadable\"'::jsonb where seq_id = :seq";
            command.Parameters.AddWithValue("seq", sequence);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     jasperfx#1470: extended progression is on by default since Marten 10, and the progression reads hydrate
    ///     the telemetry and failure columns.
    /// </summary>
    public override bool SupportsExtendedProgression => true;

    /// <summary>
    ///     The operation a projection batch queues for its progression: an insert for a first commit, from 0, and an
    ///     update guarded by the floor otherwise.
    /// </summary>
    public override async Task CommitProjectionProgressAsync(ShardName shard, long floor, long ceiling,
        CancellationToken token)
    {
        await using var session = _store.LightweightSession();
        session.QueueOperation(new EventRange(shard, floor, ceiling, null!).BuildProgressionOperation(_store.Events));
        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    public override bool SupportsHighWaterAdvance => true;

    public override bool SupportsReadYourWrites => true;

    /// <summary>
    ///     jasperfx#1482: Marten builds a projection batch again through its daemon batch pipeline
    ///     (<see cref="MartenResiliencePipelineBuilderExtensions.AddMartenDaemonBatchDefaults" />) after a transient
    ///     failure, under every error policy.
    /// </summary>
    public override bool SupportsTransientBatchRetry => true;

    /// <summary>
    ///     What Npgsql throws for an exhausted connection pool: a transient <c>NpgsqlException</c> over a
    ///     <see cref="TimeoutException" />. Marten's projection bases rethrow an <c>NpgsqlException</c> unwrapped.
    /// </summary>
    public override Exception CreateTransientBatchBuildException()
        => new NpgsqlException("The connection pool has been exhausted", new TimeoutException());

    public override int DaemonBatchRetryAttempts => MartenResiliencePipelineBuilderExtensions.DaemonBatchRetryAttempts;

    /// <summary>
    ///     jasperfx#1493: what PostgreSQL raises for a statement naming a column that does not exist (42703), the error
    ///     DaemonTests' database_errors_in_projection_code provokes through Marten's own command path.
    /// </summary>
    public override bool SupportsPermanentDatabaseErrors => true;

    public override Exception CreatePermanentDatabaseException()
        => new PostgresException("column \"no_such_column\" does not exist", "ERROR", "ERROR",
            PostgresErrorCodes.UndefinedColumn);

    /// <summary>
    ///     jasperfx#1493: AddAsyncDaemon(Disabled) and AddAsyncDaemon(ExternallyManaged) register no coordinator.
    /// </summary>
    public override bool SupportsCoordinatorHostDaemonModes => true;

    /// <summary>
    ///     jasperfx#1493: two HotCold hosts on one database elect one leader through Marten's advisory locks.
    /// </summary>
    public override bool SupportsHotColdCoordinatorHosts => true;

    /// <summary>
    ///     jasperfx#1493 (marten#5056): a repeated AddAsyncDaemon registers one coordinator per store.
    /// </summary>
    public override bool SupportsRepeatedDaemonRegistration => true;

    /// <summary>
    ///     jasperfx#1493: the ancillary store gets the suite's configuration, and the host opens sessions on it.
    /// </summary>
    public override bool SupportsAncillaryCoordinatorSessions => true;

    /// <summary>
    ///     jasperfx#1493 (marten#5754): the coordinator's health check restarts a paused shard.
    /// </summary>
    public override bool SupportsCoordinatorPausedShardRestart => true;

    /// <summary>
    ///     jasperfx#1493: the registrar replays ComplianceSubscription.StartsFromPresent onto Options.SubscribeFromPresent().
    /// </summary>
    public override bool SupportsSubscriptionStartFromPresent => true;

    public override async Task DeleteStreamEventRowsAsync(Guid streamId, CancellationToken token)
    {
        await using var conn = _store.Storage.Database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        try
        {
            await using var command = conn.CreateCommand();
            command.CommandText =
                $"delete from {_store.Options.Events.DatabaseSchemaName}.mt_events where stream_id = :id";
            command.Parameters.AddWithValue("id", streamId);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    public override async Task WriteHighWaterMarkAsync(long mark, CancellationToken token)
    {
        await using var conn = _store.Storage.Database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        try
        {
            await using var command = conn.CreateCommand();
            command.CommandText = $"""
                insert into {_store.Options.Events.DatabaseSchemaName}.mt_event_progression (name, last_seq_id, last_updated)
                values ('{ShardState.HighWaterMark}', :mark, transaction_timestamp())
                on conflict (name) do update set last_seq_id = :mark, last_updated = transaction_timestamp()
                """;
            command.Parameters.AddWithValue("mark", mark);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     jasperfx#1469: Bug_1019's rewrite. Both the alias and the CLR type name go, so neither lookup can resolve
    ///     the row.
    /// </summary>
    public override bool SupportsUnknownEventTypes => true;

    public override async Task MakeEventTypeUnknownAsync(long sequence)
    {
        await using var conn = _store.Storage.Database.CreateConnection();
        await conn.OpenAsync().ConfigureAwait(false);
        try
        {
            await using var command = conn.CreateCommand();
            command.CommandText =
                $"update {_store.Options.Events.DatabaseSchemaName}.mt_events set type = 'compliance_unknown', mt_dotnet_type = 'Compliance.Unknown, Compliance.Nowhere' where seq_id = :seq";
            command.Parameters.AddWithValue("seq", sequence);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     jasperfx#1469: FetchForExclusiveWriting and AppendExclusive take a row lock with <c>for update</c>, and a
    ///     second session waiting on it reports <c>StreamLockedException</c> when its command times out, so a
    ///     one-second timeout is what append_events_with_optimistic_or_exclusive_locks uses too.
    /// </summary>
    public override bool SupportsStreamLocking => true;

    public override IDocumentOperations OpenSessionThatGivesUpOnLocksQuickly()
        => _store.LightweightSession(new SessionOptions { Timeout = 1 });

    /// <summary>
    ///     marten#5847 (Marten 10): Marten throws the exception types lifted into JasperFx.Events
    ///     directly, so the base nominations hold for every kind but one. DefaultTenantUsageDisabled is
    ///     still Marten's own type.
    /// </summary>
    public override Type ExceptionTypeFor(ComplianceExceptionKind kind) =>
        kind switch
        {
            ComplianceExceptionKind.DefaultTenantUsageDisabled =>
                typeof(Marten.Exceptions.DefaultTenantUsageDisabledException),
            _ => base.ExceptionTypeFor(kind)
        };

    public override async ValueTask DisposeAsync()
    {
        foreach (var disposable in _disposables)
        {
            switch (disposable)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable syncDisposable:
                    syncDisposable.Dispose();
                    break;
            }
        }

        _disposables.Clear();
    }

    internal class MartenComplianceRegistrar: IComplianceStoreRegistrar
    {
        private readonly StoreOptions _options;

        public MartenComplianceRegistrar(StoreOptions options)
        {
            _options = options;
        }

        public void AddEventType(Type eventType) => _options.Events.AddEventType(eventType);

        /// <summary>
        ///     jasperfx#1472: <c>Events.MapEventType</c>, for <c>EventTypeMappingCompliance</c>'s alias facts.
        /// </summary>
        public void MapEventType(Type eventType, string eventTypeName)
            => _options.EventGraph.MapEventType(eventType, eventTypeName);

        /// <summary>
        ///     jasperfx#1472: the explicit, trim and AOT safe registration.
        /// </summary>
        public ITagTypeRegistration RegisterTagType<TTag, TInner>(Func<TTag, TInner> unwrapper, string tableSuffix)
            where TTag : notnull where TInner : notnull
            => _options.Events.RegisterTagType(unwrapper, tableSuffix);

        /// <summary>
        ///     jasperfx#1215: named transforms live on the shared <c>EventRegistry</c>.
        /// </summary>
        public void AddRewriteTransform<TEvent>(string name, Func<TEvent, TEvent> transform) where TEvent : class
            => _options.EventGraph.AddRewriteTransform(name, transform);

        /// <summary>
        ///     jasperfx#669: both binary-serialization members take the promoted
        ///     <see cref="JasperFx.Events.IEventBinarySerializer" />, which Marten's registration surface was
        ///     widened to accept in 9.26. Before that widening these could only have been implemented by
        ///     wrapping the compliance suite's serializer in a Marten-namespaced adapter — the exact
        ///     per-store duplication the promotion exists to delete.
        /// </summary>
        public void UseBinarySerializer<TEvent>(JasperFx.Events.IEventBinarySerializer serializer)
            where TEvent : notnull
            => _options.Events.UseBinarySerializer<TEvent>(serializer);

        /// <inheritdoc cref="UseBinarySerializer{TEvent}" />
        public void SetDefaultBinarySerializer(JasperFx.Events.IEventBinarySerializer serializer)
            => _options.Events.DefaultBinarySerializer = serializer;

        public ITagTypeRegistration RegisterTagType<TTag>(string tableSuffix) where TTag : notnull
            => _options.Events.RegisterTagType<TTag>(tableSuffix);

        /// <summary>
        ///     jasperfx#1349 (marten#6235): Marten's default is already on, so this only states it, through the public
        ///     <c>IEventStoreOptions.AutoDiscoverTagTypes</c> the shared <c>EventRegistry</c> property implements.
        /// </summary>
        public void AutoDiscoverTagTypes() => _options.Events.AutoDiscoverTagTypes = true;

        /// <summary>
        ///     jasperfx#1343 (marten#6225): through Marten's public <c>IEventStoreOptions</c>, which the shared
        ///     <c>EventRegistry</c> members implement.
        /// </summary>
        public void TagWith<TEvent>(Func<TEvent, object?> rule) where TEvent : notnull
            => _options.Events.TagWith(rule);

        /// <summary>
        ///     jasperfx#1356 (marten#6239): the typed rule, which records its tag type, through the overload
        ///     <c>IEventStoreOptions</c> declares.
        /// </summary>
        public void TagWith<TEvent, TTag>(Func<TEvent, TTag?> rule) where TEvent : notnull where TTag : class
            => _options.Events.TagWith<TEvent, TTag>(rule);

        /// <inheritdoc cref="TagWith{TEvent}" />
        public void TagEventsBy(Func<object, IEnumerable<object>?> tagger)
            => _options.Events.TagEventsBy(tagger);

        public void Snapshot<TDoc>(SnapshotLifecycle lifecycle) where TDoc : notnull
            => _options.Projections.Snapshot<TDoc>(lifecycle);

        /// <summary>
        ///     jasperfx#674 (#5251). Two lines against the shared <c>EventRegistry</c> surface, which is
        ///     the point: the enrollment and the cache slot are both inherited, and all the registrar
        ///     supplies is which options object the store hangs its event registry off.
        /// </summary>
        public void CacheAggregatesForWriting<TDoc>(JasperFx.Events.Fetching.IAggregateWriteCache cache)
            where TDoc : class
        {
            _options.Events.AggregateWriteCaching.Cache = cache;
            _options.Events.CacheAggregatesForWriting<TDoc>();
        }

        public void LiveAggregation<TDoc>() where TDoc : notnull
            => _options.Projections.LiveStreamAggregation<TDoc>();

        /// <summary>
        ///     jasperfx#1201 (marten#6071).
        /// </summary>
        public void SoftDeleted<TDoc>() where TDoc : notnull
            => _options.Schema.For<TDoc>().SoftDeleted();

        /// <summary>
        ///     Marten needs a strong-typed identifier registered before it can use it in LINQ and identity
        ///     mapping, so this maps straight onto StoreOptions.RegisterValueType. Polecat implements the same
        ///     seam as a no-op because it derives the same information from ValueTypeInfo when it builds the
        ///     document mapping — the asymmetry the seam exists to absorb.
        /// </summary>
        public void RegisterValueType<TValue>() where TValue : notnull
            => _options.RegisterValueType<TValue>();

        public void AddMaskingRule<TEvent>(Action<TEvent> rule) where TEvent : notnull
            => _options.Events.AddMaskingRuleForProtectedInformation(rule);

        public void AddMaskingRule<TEvent>(Func<TEvent, TEvent> rule) where TEvent : notnull
            => _options.Events.AddMaskingRuleForProtectedInformation(rule);

        /// <summary>
        ///     The name is pinned because progression is keyed on it and the products disagree on what
        ///     an unnamed subscription defaults to.
        ///
        ///     jasperfx#768 (#5343) adds the filter replay. A list declared on the shared subscription
        ///     object reaches nothing on its own: Marten wraps a bare ISubscription in its own
        ///     SubscriptionWrapper, and it is the WRAPPER the daemon reads filters from. Replaying each
        ///     declared type onto the wrapper's IncludeType is the whole of what
        ///     SupportsSubscriptionEventFilters gates.
        /// </summary>
        public void Subscribe(ComplianceSubscription subscription)
            => _options.Projections.Subscribe(subscription, x =>
            {
                x.Name = ComplianceSubscription.SubscriptionName;

                foreach (var eventType in subscription.IncludedEventTypes)
                {
                    x.IncludeType(eventType);
                }

                // jasperfx#1493: the start position lives on Marten's wrapper, so only the registrar can carry it
                if (subscription.StartsFromPresent)
                {
                    x.Options.SubscribeFromPresent();
                }
            });

        /// <summary>
        ///     jasperfx#763 (#5343). Every store spells this the same way; the seam exists because
        ///     IMessageOutbox is a per-product type, so the shared config cannot declare the property.
        /// </summary>
        public void UseMessageOutbox(RecordingMessageOutbox outbox)
            => _options.Events.MessageOutbox = outbox;

        public void AddProjection(ProjectionBase projection, ProjectionLifecycle lifecycle)
            => _options.Projections.Add((IProjectionSource<IDocumentOperations, IQuerySession>)projection, lifecycle);

        /// <summary>
        ///     jasperfx#1420: Marten's own single-tag projection, constructed bare, so the document folds itself.
        /// </summary>
        public void AddSingleTagProjection<TDoc, TTag, TId>(ProjectionLifecycle lifecycle)
            where TDoc : notnull where TTag : notnull where TId : notnull
            => _options.Projections.Add(new Marten.Events.Projections.SingleTagProjection<TDoc, TTag, TId>(), lifecycle);

        /// <summary>
        ///     jasperfx#725 (#5335) — exactly the forward-plus-adapter the seam documents: the calls are
        ///     identical across the products but the composite type is Marten's own, so the adapter's only
        ///     job is to drop the DocumentMappingExpression return value that Marten's Snapshot has and the
        ///     void-returning shared member deliberately does not.
        /// </summary>
        public void AddCompositeProjection(string name, Action<IComplianceCompositeBuilder> configure)
            => _options.Projections.CompositeProjectionFor(name,
                composite => configure(new MartenCompositeBuilder(composite)));

        private sealed class MartenCompositeBuilder: IComplianceCompositeBuilder
        {
            private readonly Marten.Events.Projections.CompositeProjection _composite;

            public MartenCompositeBuilder(Marten.Events.Projections.CompositeProjection composite)
            {
                _composite = composite;
            }

            public void Snapshot<TDoc>(int stageNumber) where TDoc : notnull
                => _composite.Snapshot<TDoc>(stageNumber);

            public AsyncOptions Options => _composite.Options;

            /// <summary>
            ///     #5540 / jasperfx#917. The same forward-plus-cast shape as
            ///     <see cref="MartenComplianceRegistrar.AddProjection" />, and for the same reason: the shared
            ///     builder interface is not generic over the session pair, so it can only hand over a
            ///     <see cref="ProjectionBase" /> and leave the downcast to Marten's own projection source type
            ///     here.
            /// </summary>
            /// <remarks>
            ///     Needed because a <see cref="Snapshot{TDoc}" /> member cannot express what the phantom-deletion
            ///     fact's stage 2 has to be — a projection that RECORDS the synthetic
            ///     <c>ProjectionDeleted&lt;TDoc,TId&gt;</c> events stage 1 hands downstream.
            /// </remarks>
            public void Add(ProjectionBase projection, int stageNumber)
                => _composite.Add((IProjectionSource<IDocumentOperations, IQuerySession>)projection, stageNumber);

            /// <summary>
            ///     jasperfx#1527: Marten's own single-tag projection, bare, as a member of the composite stage.
            /// </summary>
            public void AddSingleTagProjection<TDoc, TTag, TId>(int stageNumber)
                where TDoc : notnull where TTag : notnull where TId : notnull
                => _composite.Add(new Marten.Events.Projections.SingleTagProjection<TDoc, TTag, TId>(), stageNumber);
        }
    }

    internal class MartenComplianceBatch: IComplianceBatch
    {
        private readonly IBatchedQuery _batch;

        public MartenComplianceBatch(IBatchedQuery batch)
        {
            _batch = batch;
        }

        public Task<bool> EventsExist(EventTagQuery query) => _batch.Events.EventsExist(query);

        public Task<IEventBoundary<T>> FetchForWritingByTags<T>(EventTagQuery query) where T : class
            => _batch.Events.FetchForWritingByTags<T>(query);

        // jasperfx#1466: the batched rows of the fetch matrix
        public Task<IEventStream<T>> FetchForWriting<T>(Guid id) where T : class
            => _batch.Events.FetchForWriting<T>(id);

        public Task<IEventStream<T>> FetchForWriting<T>(Guid id, long expectedVersion) where T : class
            => _batch.Events.FetchForWriting<T>(id, expectedVersion);

        public Task<IEventStream<T>> FetchForExclusiveWriting<T>(Guid id) where T : class
            => _batch.Events.FetchForExclusiveWriting<T>(id);

        public Task<T?> FetchLatest<T>(Guid id) where T : class => _batch.Events.FetchLatest<T>(id);

        public Task<IEventStream<T>> FetchForWriting<T>(string key) where T : class
            => _batch.Events.FetchForWriting<T>(key);

        public Task<IEventStream<T>> FetchForWriting<T>(string key, long expectedVersion) where T : class
            => _batch.Events.FetchForWriting<T>(key, expectedVersion);

        public Task<IEventStream<T>> FetchForExclusiveWriting<T>(string key) where T : class
            => _batch.Events.FetchForExclusiveWriting<T>(key);

        public Task<T?> FetchLatest<T>(string key) where T : class => _batch.Events.FetchLatest<T>(key);

        // jasperfx#1472: the batched tag reads, under the same names on Marten's IBatchEvents
        public Task<IReadOnlyList<IEvent>> QueryByTags(EventTagQuery query) => _batch.Events.QueryByTags(query);

        public Task<T?> AggregateByTags<T>(EventTagQuery query) where T : class
            => _batch.Events.AggregateByTags<T>(query);

        // marten#6412 item 6 (JasperFx 3.42): a document load beside the tag reads, through the typed overloads
        public Task<T?> Load<T>(object id) where T : class => id switch
        {
            Guid guid => _batch.Load<T>(guid),
            string text => _batch.Load<T>(text),
            _ => _batch.Load<T>(id)
        };

        public Task Execute(CancellationToken token = default) => _batch.Execute(token);
    }
}
