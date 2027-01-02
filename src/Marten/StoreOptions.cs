#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Exceptions;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Metadata;
using Marten.Schema;
using Marten.Schema.Identity.Sequences;
using Marten.Services;
using Marten.Services.Json;
using Marten.Storage;
using Marten.Storage.Metadata;
using Marten.Util;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Polly;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Weasel.Postgresql.Connections;
using System.Diagnostics.CodeAnalysis;

namespace Marten;

/// <summary>
///     StoreOptions supplies all the necessary configuration
///     necessary to customize and bootstrap a working
///     DocumentStore
/// </summary>
public partial class StoreOptions: IReadOnlyStoreOptions, IMigrationLogger, IDocumentSchemaResolver, IDescribeMyself
{
    public const int DefaultTimeout = 5;
    internal const string? NoConnectionMessage = "No tenancy is configured! Ensure that you provided connection string in `AddMarten` method or called `UseNpgsqlDataSource`";

    // #6191: one stable delegate, composed when called from the base builder (Marten's own, or the one supplied
    // to Connection(Func<string, NpgsqlDataSourceBuilder>, NpgsqlDataSource)), Marten's Npgsql logging and every
    // ConfigureNpgsqlDataSourceBuilder() action. Supplying a base builder no longer throws the others away.
    internal Func<string, NpgsqlDataSourceBuilder> NpgsqlDataSourceBuilderFactory => _npgsqlDataSourceBuilderFactory;

    internal INpgsqlDataSourceFactory NpgsqlDataSourceFactory
    {
        get => _npgsqlDataSourceFactory;
        private set => _npgsqlDataSourceFactory = value;
    }

    internal readonly List<Action<ISerializer>> SerializationConfigurations = new();

    private readonly List<IDocumentPolicy> _policies =
    [
        new VersionedPolicy(), new SoftDeletedPolicy(), new TrackedPolicy(), new TenancyPolicy(),
        new ProjectionDocumentPolicy()
    ];

    private readonly List<IDocumentPolicy> _postPolicies = new() { new ProjectionVersionAliasPolicy() };

    /// <summary>
    ///     Register "initial data loads" that will be applied to the DocumentStore when it is
    ///     bootstrapped
    /// </summary>
    internal readonly List<IInitialData> InitialData = new();

    /// <summary>
    /// Configure tenant id behavior within this Marten DocumentStore
    /// </summary>
    public TenantIdStyle TenantIdStyle
    {
        get => _tenantIdStyle.HasValue ? _tenantIdStyle.Value : TenantIdStyle.CaseSensitive;
        set => _tenantIdStyle = value;
    }

    internal ImList<Type> LiveAggregateTypesWithNoIdentity { get; private set; } = ImList<Type>.Empty;

    internal void RegisterAggregateTypeWithNoIdentity(Type aggregateType)
    {
        LiveAggregateTypesWithNoIdentity = LiveAggregateTypesWithNoIdentity.Push(aggregateType);
    }

    /// <summary>
    ///     Add, remove, or reorder global session listeners
    /// </summary>
    [IgnoreDescription]
    public List<IDocumentSessionListener> Listeners { get; } = new();

    /// <summary>
    ///     Register a store-agnostic <see cref="JasperFx.Events.Documents.IDocumentCommitListener" />
    ///     (jasperfx#679) to be invoked after every successful session commit.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     Sugar over <see cref="Listeners" />, and the only public way to do this: the adapter that
    ///     bridges the contract's signature onto Marten's <see cref="IDocumentSessionListener" /> is
    ///     internal, because it is an implementation detail of the bridge rather than something a
    ///     user should construct or subclass.
    ///     </para>
    ///     <para>
    ///     Anything registered as an <c>IDocumentCommitListener</c> in the container is swept onto
    ///     the PRIMARY store automatically by <c>AddMarten</c>. This method is what an ancillary
    ///     store (<c>AddMartenStore&lt;T&gt;</c>) uses to opt in, via
    ///     <c>services.ConfigureMarten&lt;T&gt;(opts =&gt; opts.AddCommitListener(listener))</c> —
    ///     the same split <c>IInitialData</c> already has.
    ///     </para>
    /// </remarks>
    public StoreOptions AddCommitListener(JasperFx.Events.Documents.IDocumentCommitListener listener)
    {
        if (listener == null) throw new ArgumentNullException(nameof(listener));

        Listeners.Add(new DocumentCommitListenerAdapter(listener));
        return this;
    }

    /// <summary>
    ///     Declare that <typeparamref name="TDoc" /> is identified by the strong-typed id
    ///     <typeparamref name="TWrapper" />, which wraps a <typeparamref name="TInner" />. Only needed for
    ///     Native AOT.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         #5589. Marten's identity path closes a chain of generics over your id type at runtime, which a
    ///         Native AOT image cannot do unless the instantiations were rooted at compile time. Naming all
    ///         three types here is what roots them — the same reason
    ///         <c>Projections.LiveStreamAggregation&lt;TDoc, TId&gt;()</c> exists alongside the overload that
    ///         infers the identity. Without it, one strong-typed id anywhere in the store fails the
    ///         application while the first document's mapping is built:
    ///     </para>
    ///     <code>
    ///     System.MissingMethodException: No parameterless constructor defined for type
    ///     'Marten.Schema.Identity.ValueTypeIdSelectClause`2[YourId,System.Guid]'
    ///     </code>
    ///     <para>
    ///         Under a JIT this is a no-op worth nothing and costing nothing: the reflective path still runs
    ///         for anything unregistered. Call it from the same configuration lambda as
    ///         <c>Schema.For&lt;TDoc&gt;()</c> — anywhere before the store builds its mappings will do.
    ///     </para>
    ///     <para>
    ///         The document type is part of the signature because it has to be: the closed-shape storage
    ///         subtree is closed over the document as well as the id, so an id-only registration would get the
    ///         store through bootstrap and then fail on the first session that touched the document.
    ///     </para>
    ///     <para>
    ///         F# single-case discriminated-union ids are not covered — they are reference types, and their
    ///         select clause is a different generic. They still work under a JIT.
    ///     </para>
    /// </remarks>
    public StoreOptions RegisterValueTypeId<TDoc, TWrapper, TInner>()
        where TDoc : notnull
        where TWrapper : struct
        where TInner : notnull
    {
        ValueTypeIdRegistry.Register<TDoc, TWrapper, TInner>();
        return this;
    }

    /// <summary>
    ///     Declare a value type — an <c>enum</c> or <c>struct</c> from your own assembly — that you
    ///     project or aggregate as a scalar: <c>Select(x =&gt; x.Status)</c>,
    ///     <c>MaxAsync(x =&gt; x.Status)</c>. Only needed for Native AOT.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         #5635. Marten's scalar select clause and its nullable selector are declared
    ///         <c>where T : struct</c>. #5624 roots every other projected type from
    ///         <c>MartenLinqQueryable&lt;T&gt;</c>, which every projection passes through — but that
    ///         class constrains its own <c>T</c> to <c>notnull</c>, and C# cannot close a
    ///         struct-constrained generic from there. Marten roots the scalar types it renders
    ///         natively itself, so <c>decimal</c>, <c>Guid</c> and <c>DateOnly</c> need nothing; a
    ///         type declared in your assembly is the one it cannot name. Without this, under AOT:
    ///     </para>
    ///     <code>
    ///     System.MissingMethodException: No parameterless constructor defined for type
    ///     'Marten.Linq.SqlGeneration.NewScalarSelectClause`1[YourEnum]'
    ///     </code>
    ///     <para>
    ///         Under a JIT this is a no-op costing nothing: the reflective path still runs for
    ///         anything unregistered. Call it from the same configuration lambda as
    ///         <c>Schema.For&lt;TDoc&gt;()</c>.
    ///     </para>
    ///     <para>
    ///         Only bare scalar projections need it. Projecting the same enum as a member of a named
    ///         type — <c>Select(x =&gt; new StatusView { Status = x.Status })</c> — already works
    ///         natively, and so does filtering on it.
    ///     </para>
    /// </remarks>
    public StoreOptions RegisterScalarType<T>() where T : struct
    {
        Marten.Linq.SqlGeneration.SelectClauseResolvers.RegisterValueType<T>();
        return this;
    }

    /// <summary>
    ///     Types that should be treated as "child document" containers (JSONB) when
    ///     resolving LINQ members. The optional <c>Marten.Newtonsoft</c> package
    ///     adds <c>Newtonsoft.Json.Linq.JObject</c> here via its
    ///     <c>UseNewtonsoftForSerialization</c> extension method, so users with
    ///     <c>JObject</c> properties keep child-document behavior.
    /// </summary>
    [IgnoreDescription]
    internal HashSet<Type> ChildDocumentTypes { get; } = new();

    /// <summary>
    /// Used to enable or disable Marten's OpenTelemetry features for just this session.
    /// </summary>
    [ChildDescription]
    public OpenTelemetryOptions OpenTelemetry { get; } = new();

    /// <summary>
    ///     Modify the document and event store database mappings for indexes and searching options
    /// </summary>
    public readonly MartenRegistry Schema;

    private string _databaseSchemaName = SchemaConstants.DefaultSchema;

    private IMartenLogger _logger = new NulloMartenLogger();

    private ISerializer? _serializer;

    private AutoCreate? _autoCreate;

    private ResourceMigrationFailureMode? _resourceMigrationFailureMode;

    /// <summary>
    ///     Whether or Marten should attempt to create any missing database schema objects at runtime. This
    ///     property is "CreateOrUpdate" by default for more efficient development, but can be set to lower values for production usage.
    ///
    /// You can also use the IServiceCollection.AddJasperFx() syntax to configure the AutoCreate setting globally
    /// within your application for all JasperFx / "Critter Stack" tools
    /// </summary>
    public AutoCreate AutoCreateSchemaObjects
    {
        get
        {
            return _autoCreate ?? AutoCreate.CreateOrUpdate;
        }
        set
        {
            _autoCreate = value;
        }
    }

    /// <summary>
    /// #4750: controls whether a failure to apply schema/migration changes at application startup
    /// (e.g. losing the global migration advisory lock during a multi-replica rolling deploy) aborts
    /// startup. Defaults to <see cref="JasperFx.ResourceMigrationFailureMode.FailFast"/> (throw). Set to
    /// <see cref="JasperFx.ResourceMigrationFailureMode.ContinueOnFailures"/> to log and continue starting up.
    /// When a database fails to migrate, a lost migration lock included, the <c>IInitialData</c> seeders are
    /// skipped, because the schema they would write to may not be the configured one yet.
    /// If left unset it is inherited from the active JasperFx profile
    /// (<c>JasperFxOptions.ActiveProfile.ResourceMigrationFailureMode</c>); set it explicitly to override
    /// the profile for this store. You can also configure it globally for all Critter Stack tools via
    /// <c>IServiceCollection.AddJasperFx()</c>.
    /// </summary>
    public ResourceMigrationFailureMode ResourceMigrationFailureMode
    {
        get => _resourceMigrationFailureMode ?? ResourceMigrationFailureMode.FailFast;
        set => _resourceMigrationFailureMode = value;
    }

    public StoreOptions()
    {
        Schema = new MartenRegistry(this);
        _storage = new StorageFeatures(this);

        _providers = new ProviderGraph(this);
        _advanced = new AdvancedOptions(this);

        _eventGraph = new EventGraph(this);
        _projections = new ProjectionOptions(this);

        _linq = new LinqParsing(this);

        // Default Polly setup
        ResiliencePipeline = new ResiliencePipelineBuilder().AddMartenDefaults().Build();
        WriteResiliencePipeline = new ResiliencePipelineBuilder().AddMartenWriteDefaults().Build();
        DaemonResiliencePipeline = new ResiliencePipelineBuilder().AddMartenDaemonBatchDefaults().Build();

        // The logging goes into the builder factory rather than only into this data source factory, so that
        // every factory rebuilt from it -- ConfigureNpgsqlDataSourceBuilder(), Connection(NpgsqlDataSource) --
        // keeps it. Building it into the data source factory alone lost it the moment pgvector, NodaTime or the
        // DCB HStore mode configured the builder.
        _npgsqlDataSourceBuilderFactory = createNpgsqlDataSourceBuilder;
        NpgsqlDataSourceFactory = new DefaultNpgsqlDataSourceFactory(NpgsqlDataSourceBuilderFactory);
    }

    private NpgsqlDataSourceBuilder createNpgsqlDataSourceBuilder(string connectionString)
    {
        var builder = _suppliedNpgsqlDataSourceBuilderFactory?.Invoke(connectionString)
                      ?? new NpgsqlDataSourceBuilder(connectionString);

        // Read when each builder is made, not when the store is configured: AddMarten() assigns LogFactory
        // after the application's own configuration has run
        if (LogFactory != null && !DisableNpgsqlLogging)
        {
            builder.UseLoggerFactory(LogFactory);
        }

        foreach (var configure in _npgsqlDataSourceBuilderConfigurations)
        {
            configure(builder);
        }

        return builder;
    }

    /// <summary>
    /// Npgsql logging is absurdly noisy. <b>Marten 9 flipped the default to <c>true</c></b> —
    /// set this back to <c>false</c> (or call <see cref="RestoreV8Defaults"/>) to restore the
    /// V8-era behavior of forwarding Npgsql's internal logger.
    /// </summary>
    public bool DisableNpgsqlLogging { get; set; } = true;

    /// <summary>
    /// Configure and override the Polly error handling policies for this DocumentStore
    /// </summary>
    /// <remarks>
    /// This governs reads and other idempotent operations. It deliberately does <b>not</b> touch the
    /// commit path: a unit of work is not idempotent, so replaying one can append the same events
    /// twice, and that protection should not come off as a side effect of tuning retries elsewhere.
    /// Use <see cref="ConfigureWritePolly"/> to take over commits as well.
    /// </remarks>
    /// <param name="configure"></param>
    public void ConfigurePolly(Action<ResiliencePipelineBuilder> configure)
    {
        var builder = new ResiliencePipelineBuilder();
        configure(builder);

        ResiliencePipeline = builder.Build();
    }

    /// <summary>
    /// Configure and override the Polly error handling policies used when committing a unit of work.
    /// </summary>
    /// <remarks>
    /// Marten's default here is much narrower than <see cref="ConfigurePolly"/>. Overriding it means
    /// taking on the duplicate-append hazard: a commit carrying event appends cannot be safely
    /// replayed when the outcome of the previous attempt is unknown.
    /// </remarks>
    public void ConfigureWritePolly(Action<ResiliencePipelineBuilder> configure)
    {
        var builder = new ResiliencePipelineBuilder();
        configure(builder);

        WriteResiliencePipeline = builder.Build();
    }

    /// <summary>
    ///     Replace the pipeline the async daemon builds each projection batch through (jasperfx#1256).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The daemon only hands this pipeline a failure JasperFx judged transient, like a connection pool
    ///         timeout, a command timeout, a deadlock or a dropped connection, and never one from your projection's
    ///         own code. By default the batch is built again up to 3 times with a short exponential backoff (250ms,
    ///         doubling, with jitter), and then the shard pauses with <c>ShardFailure.IsTransient</c> true. An empty
    ///         pipeline, <c>ConfigureDaemonPolly(_ =&gt; { })</c>, pauses the shard on the first transient failure.
    ///         To keep the default and add to it, call
    ///         <see cref="MartenResiliencePipelineBuilderExtensions.AddMartenDaemonBatchDefaults" /> on the builder.
    ///     </para>
    ///     <para>
    ///         Building a batch again is safe in a way that replaying a session command is not: nothing has been
    ///         written when the build fails, and the batch is sliced again from the same events. This pipeline does
    ///         not replace <see cref="ConfigurePolly" />, which still covers each command the build runs. A retry
    ///         on both multiplies.
    ///     </para>
    /// </remarks>
    public void ConfigureDaemonPolly(Action<ResiliencePipelineBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new ResiliencePipelineBuilder();
        configure(builder);

        DaemonResiliencePipeline = builder.Build();
    }

    /// <summary>
    /// Extend default error handling policies for this DocumentStore.
    /// Any user supplied policies will take precedence over the default policies.
    /// </summary>
    /// <remarks>
    /// As with <see cref="ConfigurePolly"/>, this leaves the commit path alone. Use
    /// <see cref="ExtendWritePolly"/> for that.
    /// </remarks>
    public void ExtendPolly(Action<ResiliencePipelineBuilder> configure)
    {
        var builder = new ResiliencePipelineBuilder();
        configure(builder);

        ResiliencePipeline = builder.AddMartenDefaults().Build();
    }

    /// <summary>
    /// Extend the default error handling policies used when committing a unit of work.
    /// Any user supplied policies will take precedence over Marten's write defaults.
    /// </summary>
    public void ExtendWritePolly(Action<ResiliencePipelineBuilder> configure)
    {
        var builder = new ResiliencePipelineBuilder();
        configure(builder);

        WriteResiliencePipeline = builder.AddMartenWriteDefaults().Build();
    }

    /// <summary>
    /// The PostgreSQL session setting name used for RLS tenant identification.
    /// Null means RLS is disabled. Defaults to null.
    /// </summary>
    public string? RlsTenantSessionSetting { get; private set; }

    private static readonly Regex RlsSettingNamePattern =
        new(@"^[a-zA-Z_][a-zA-Z0-9_]*\.[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.Compiled);

    /// <summary>
    /// Enable PostgreSQL Row Level Security. Marten will:
    /// 1. Call set_config('{settingName}', '{tenantId}', false) on every connection
    /// 2. Automatically create RLS policies on conjoined-tenancy tables
    /// </summary>
    /// <param name="settingName">
    /// The PostgreSQL session setting name to use. Must be a qualified custom GUC
    /// identifier of the form "prefix.name" (letters, digits, underscores only).
    /// Defaults to "app.tenant_id".
    /// </param>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="settingName"/> is not a qualified identifier.
    /// Required because the setting name is interpolated into <c>current_setting(...)</c>
    /// inside the generated RLS policy DDL.
    /// </exception>
    public void UseRowLevelSecurity(string settingName = "app.tenant_id")
    {
        if (!RlsSettingNamePattern.IsMatch(settingName))
        {
            throw new ArgumentException(
                $"Setting name '{settingName}' is not a valid PostgreSQL custom GUC identifier. " +
                "Expected form: 'prefix.name' using letters, digits, and underscores.",
                nameof(settingName));
        }

        RlsTenantSessionSetting = settingName;
    }

    /// <summary>
    /// Polly policies for retries within Marten command execution
    /// </summary>
    internal ResiliencePipeline ResiliencePipeline { get; set; }

    /// <summary>
    ///     Polly policies for retries around a unit-of-work commit. Separate from
    ///     <see cref="ResiliencePipeline" /> because a commit is not idempotent: it carries event appends,
    ///     and replaying a batch that already committed server-side appends them twice. See
    ///     <see cref="WriteRetryClassifier" /> for the rationale and the SQLSTATE allowlist.
    /// </summary>
    internal ResiliencePipeline WriteResiliencePipeline { get; set; }

    /// <summary>
    ///     jasperfx#1256. The pipeline the async daemon builds a projection batch through, so a batch whose build
    ///     failed transiently (a dropped connection, a deadlock, a command timeout, an exhausted pool) is built again
    ///     under every error policy before the shard pauses with <c>ShardFailure.IsTransient</c> true. Set with
    ///     <see cref="ConfigureDaemonPolly" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Deliberately not <see cref="ResiliencePipeline" />: every command in the build already runs through
    ///         that pipeline inside its session, and the two would nest (#5587, and see
    ///         <c>DocumentStore.DaemonLoaderPipeline</c>). The default is its own, small policy
    ///         (<see cref="MartenResiliencePipelineBuilderExtensions.AddMartenDaemonBatchDefaults" />): three retries with a
    ///         short exponential backoff, and it retries timeouts, which the session pipeline does not.
    ///     </para>
    /// </remarks>
    internal ResiliencePipeline DaemonResiliencePipeline { get; set; }

    /// <summary>
    ///     How long <c>ApplyAllDatabaseChangesOnStartup()</c> waits for the advisory lock named by
    ///     <see cref="ApplyChangesLockId" /> before giving up. Default 10 seconds.
    /// </summary>
    /// <remarks>
    ///     #5529. This used to be a fixed ladder of three retries — 50ms, 100ms, 250ms — giving a store about
    ///     400ms to win the lock or fail startup. That is ample for the multi-replica rolling deploy the lock
    ///     was designed for, where the loser only has to outlast a peer's <em>finished</em> migration. It is not
    ///     enough when the loser has to outlast a migration that is still running, which is what happens when
    ///     more than one store shares a database inside one host.
    ///     <para>
    ///     Raised on evidence rather than suspicion, and the order mattered. While weasel#659 was unfixed the
    ///     lock was stranded permanently by any migration that threw, and a longer wait provably changed
    ///     nothing — every loser simply waited out the whole budget. Once Weasel 9.37.0 released the lock on
    ///     the failure path, the residue showed up as a genuine race: Bobcat's retry ledger recorded
    ///     <c>Bug_4187_ancillary_store_isolation</c> failing attempt 1 with "Unable to attain the global lock in
    ///     time" and passing attempt 2, which is a budget problem rather than a strand.
    ///     </para>
    ///     <para>
    ///     Raise it further for a host with many stores on one database, or a large schema. Lowering it trades
    ///     waiting for a refused startup.
    ///     </para>
    /// </remarks>
    public TimeSpan ApplyChangesLockTimeout { get; set; } = 10.Seconds();

    /// <summary>
    ///     Advisory lock id is used by the ApplyChangesOnStartup() option to serialize access to making
    ///     schema changes from multiple application nodes
    /// </summary>
    public int ApplyChangesLockId
    {
        get => _applyChangesLockId;
        set => _applyChangesLockId = value;
    }

    /// <summary>
    ///     Used internally by the MartenActivator
    /// </summary>
    internal bool ShouldApplyChangesOnStartup
    {
        get => _shouldApplyChangesOnStartup;
        set => _shouldApplyChangesOnStartup = value;
    }

    /// <summary>
    ///     Used internally by the MartenActivator
    /// </summary>
    internal bool ShouldAssertDatabaseMatchesConfigurationOnStartup
    {
        get => _shouldAssertDatabaseMatchesConfigurationOnStartup;
        set => _shouldAssertDatabaseMatchesConfigurationOnStartup = value;
    }

    /// <summary>
    ///     Configuration for all event store projections
    /// </summary>
    [ChildDescription]
    public ProjectionOptions Projections => _projections;

    // This would only be set for "additional" document stores
    /// <summary>
    ///     The name every store-level surface uses for "not named" — see <see cref="StoreName" />.
    /// </summary>
    public const string DefaultStoreName = "Main";

    public string StoreName { get; set; } = DefaultStoreName;

    /// <summary>
    /// The main application assembly. Defaults to <see cref="Assembly.GetEntryAssembly"/>;
    /// override only when the entry-assembly heuristic can't find the consumer's
    /// project (e.g. test runners, plug-in hosts). Used by
    /// <see cref="AutoRegister"/> assembly scanning.
    /// </summary>
    public Assembly? ApplicationAssembly { get; set; }

    /// <summary>
    /// GH-3521 (jasperfx#543): buffered from <see cref="JasperFxOptions.ApplicationAssemblyReuseWarning"/>
    /// during <see cref="ReadJasperFxOptions"/> and surfaced once at startup by
    /// <see cref="Services.MartenActivator"/> (which has a logger). Non-null only when this host adopted an
    /// application assembly pinned by an EARLIER host in the same process (a process-wide value) that differs
    /// from where this store was registered — the multi-host test-harness divergence case. Null otherwise.
    /// </summary>
    internal string? ApplicationAssemblyReuseWarning { get; set; }

    internal void ReadJasperFxOptions(JasperFxOptions? options)
    {
        if (options == null) return;

        if (!_tenantIdStyle.HasValue)
        {
            _tenantIdStyle = options.TenantIdStyle;
        }

        ApplicationAssembly ??= options.ApplicationAssembly;

        // GH-3521: buffer JasperFx's application-assembly-reuse warning so MartenActivator can log it once
        // at startup where a logger is available (JasperFx is a library with no always-on startup service).
        ApplicationAssemblyReuseWarning ??= options.ApplicationAssemblyReuseWarning;
        _autoCreate ??= options.ActiveProfile.ResourceAutoCreate;
        _resourceMigrationFailureMode ??= options.ActiveProfile.ResourceMigrationFailureMode;

        // CritterWatch / advanced-tooling opt-in: when the JasperFx host turns on
        // EnableAdvancedTracking, every Marten DocumentStore in the container
        // (main + ancillary) opts into extended progression tracking so downstream
        // tools (CritterWatch in particular) see the richer per-shard state.
        if (options.EnableAdvancedTracking)
        {
            Events.EnableExtendedProgressionTracking = true;

            // Forward each committed unit of work's appended events to the storage-agnostic
            // IEventStoreInstrumentation.AppendObserver so CritterWatch can record runtime-observed
            // "appends" edges (#4782). Applied to every store in the container (main + ancillary),
            // since ReadJasperFxOptions runs for both.
            if (!Listeners.OfType<AppendEventObservationListener>().Any())
            {
                Listeners.Add(new AppendEventObservationListener(EventGraph));
            }
        }
    }

    /// <summary>
    ///     Access to adding custom schema features to this Marten-enabled Postgresql database
    /// </summary>
    [ChildDescription]
    public StorageFeatures Storage => _storage;

    internal Action<IDatabaseCreationExpressions>? CreateDatabases
    {
        get => _createDatabases;
        set => _createDatabases = value;
    }

    internal IProviderGraph Providers => _providers;

    /// <summary>
    ///     Advanced configuration options for this DocumentStore
    /// </summary>
    [ChildDescription]
    public AdvancedOptions Advanced => _advanced;

    internal EventGraph EventGraph => _eventGraph;

    /// <summary>
    ///     Configuration of event streams and projections
    /// </summary>
    [ChildDescription]
    public IEventStoreOptions Events => EventGraph;

    /// <summary>
    ///     Extension point to add custom Linq query parsers
    /// </summary>
    [IgnoreDescription]
    public LinqParsing Linq => _linq;

    /// <summary>
    ///     Apply conventional policies to how documents are mapped
    /// </summary>
    [IgnoreDescription]
    public PoliciesExpression Policies => new(this);


    void IMigrationLogger.SchemaChange(string sql)
    {
        Logger().SchemaChange(sql);
    }

    void IMigrationLogger.OnFailure(DbCommand command, Exception ex)
    {
        throw new MartenSchemaException("All Configured Changes", command.CommandText, ex);
    }

    IReadOnlyAdvancedOptions IReadOnlyStoreOptions.Advanced => Advanced;

    /// <summary>
    ///     PostgreSQL's identifier limit, <c>NAMEDATALEN - 1</c>. Compile-time in the server, so 63 for every
    ///     stock build — note that setting a <c>NAMEDATALEN</c> environment variable does nothing.
    /// </summary>
    internal const int MaxIdentifierLength = 63;

    /// <summary>
    ///     Sets the database default schema name used to store the documents.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         #5536. Truncated to <see cref="MaxIdentifierLength" /> here, because PostgreSQL truncates it
    ///         anyway and Marten has to look for its objects under the name the <em>server</em> stored. Left
    ///         whole, the two disagreed: Marten kept querying for the full name, found nothing, concluded every
    ///         object was missing, and re-issued DDL that the server resolved against the truncated schema where
    ///         those objects already existed. The first apply passed and the second failed with
    ///         <c>42710: constraint "fkey_mt_events_stream_id" for relation "mt_events" already exists</c> — an
    ///         error naming nothing to do with the schema name, on a migration that could never settle.
    ///     </para>
    ///     <para>
    ///         Truncating rather than throwing is deliberate. An over-long name is already truncated by the
    ///         server today, so this changes nothing about <em>where</em> anyone's data lives — it only makes
    ///         Marten agree with reality. Refusing the name instead would have been a breaking change for every
    ///         application that has such a name and never happened to re-apply, and it broke dozens of tests in
    ///         this repository whose schema is derived from a long class name.
    ///     </para>
    ///     <para>
    ///         Two distinct long names that share their first 63 characters still collide — but they collide in
    ///         PostgreSQL today for exactly the same reason, so this neither introduces nor worsens that.
    ///     </para>
    /// </remarks>
    public string DatabaseSchemaName
    {
        get => _databaseSchemaName;
        set
        {
            var lowered = value.ToLowerInvariant();
            _databaseSchemaName = lowered.Length > MaxIdentifierLength
                ? lowered[..MaxIdentifierLength]
                : lowered;
        }
    }

    private string? _eventModelName;

    /// <summary>
    ///     Name of the Event Model that this store's projections contribute their derived slices to.
    ///     Leave null to contribute to the model named after the service (<c>JasperFxOptions.ServiceName</c>),
    ///     which is the one Wolverine derives too, or, when no service name is set, to the default model,
    ///     <c>ProjectionEventModelSource.DefaultModelName</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Set this to the same name a host passes to <c>AddEventModel("Something", …)</c>. Slices
    ///         merge by model name, so leaving it null while the application named its own model
    ///         assembles TWO models — the host's and this one — which surfaces as "expected exactly
    ///         one assembled model" and names neither Marten nor the line that caused it (#5405).
    ///     </para>
    ///     <para>
    ///         This lives on StoreOptions rather than as a parameter on <c>AddMarten</c> so that
    ///         naming a model never changes a public method signature. It is read when the Event
    ///         Model is assembled, not when the store is registered, so it does not matter whether
    ///         <c>AddEventModel</c> runs before or after <c>AddMarten</c>.
    ///     </para>
    /// </remarks>
    public string? EventModelName
    {
        get => _eventModelName;
        set
        {
            // An empty string is a legal model name that reproduces the very bug this setting
            // prevents, with a blank where the name should be. Null is how you say "the default".
            if (value is not null && string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(
                    "The Event Model name cannot be empty or whitespace. Leave it null to contribute to the default model.",
                    nameof(value));
            }

            _eventModelName = value;
        }
    }

    /// <summary>
    ///     Used to validate database object name lengths against Postgresql's NAMEDATALEN property to avoid
    ///     Marten getting confused when comparing database schemas against the configuration. See
    ///     https://www.postgresql.org/docs/current/static/sql-syntax-lexical.html
    ///     for more information. This does NOT adjust NAMEDATALEN for you.
    /// </summary>
    public int NameDataLength
    {
        get => Advanced.Migrator.NameDataLength;
        set => Advanced.Migrator.NameDataLength = value;
    }

    /// <summary>
    ///     Gets Enum values stored as either integers or strings. This is configured on your ISerializer
    /// </summary>
    public EnumStorage EnumStorage => Serializer().EnumStorage;


    /// <summary>
    ///     Sets the batch size for updating or deleting documents in IDocumentSession.SaveChanges() /
    ///     IUnitOfWork.ApplyChanges()
    /// </summary>
    public int UpdateBatchSize
    {
        get => _updateBatchSize;
        set => _updateBatchSize = value;
    }

    /// <summary>
    ///     Retrieve the currently configured serializer
    /// </summary>
    /// <returns></returns>
    public ISerializer Serializer()
    {
        if (_serializer == null)
        {
            _serializer = SerializerFactory.New();
            applyV9SerializerDefaults(_serializer);
            foreach (var configure in SerializationConfigurations)
            {
                configure(_serializer);
            }
        }

        return _serializer;
    }

    /// <summary>
    ///     Retrieve the currently configured logger for this DocumentStore
    /// </summary>
    /// <returns></returns>
    public IMartenLogger Logger()
    {
        return _logger ?? new NulloMartenLogger();
    }

    IReadOnlyList<IDocumentType> IReadOnlyStoreOptions.AllKnownDocumentTypes()
    {
        // 9.0: AllDocumentMappings is now lazily populated (#4303); force
        // every registered type to materialize before snapshotting the list.
        Storage.BuildAllMappings();
        return Storage.AllDocumentMappings.OfType<IDocumentType>().ToList();
    }


    IDocumentType IReadOnlyStoreOptions.FindOrResolveDocumentType(Type documentType)
    {
        return (Storage.FindMapping(documentType).Root as IDocumentType)!;
    }

    void IReadOnlyStoreOptions.AssertDocumentTypeIsSoftDeleted(Type documentType)
    {
        var mapping = Storage.FindMapping(documentType) as IDocumentMapping;
        if (mapping is null || mapping.DeleteStyle == DeleteStyle.Remove)
        {
            throw new InvalidOperationException(
                $"Document type {documentType.FullNameInCode()} is not configured as soft deleted");
        }
    }

    /// <summary>
    ///     Get or set the tenancy model for this DocumentStore
    /// </summary>
    [IgnoreDescription]
    public ITenancy Tenancy
    {
        get => (_tenancy ?? throw new InvalidOperationException(
                NoConnectionMessage))
            .Value;
        set => _tenancy = new Lazy<ITenancy>(() => value);
    }

    private Lazy<ITenancy>? _tenancy;
    private readonly Func<string, NpgsqlDataSourceBuilder> _npgsqlDataSourceBuilderFactory;
    private Func<string, NpgsqlDataSourceBuilder>? _suppliedNpgsqlDataSourceBuilderFactory;
    private readonly List<Action<NpgsqlDataSourceBuilder>> _npgsqlDataSourceBuilderConfigurations = new();
    private INpgsqlDataSourceFactory _npgsqlDataSourceFactory;

    // #6188: true while the data source factory is one the caller handed to DataSourceFactory(). Marten never
    // replaces such a factory when it rebuilds its own after ConfigureNpgsqlDataSourceBuilder().
    private bool _dataSourceFactoryWasSupplied;

    /// <summary>
    /// #4874: false when the primary NpgsqlDataSource was supplied by the caller
    /// (<see cref="Connection(NpgsqlDataSource)"/> / <c>UseNpgsqlDataSource</c>) and Marten must not
    /// dispose it. True (default) when Marten built the data source from a connection string and owns
    /// its lifetime.
    /// </summary>
    internal bool OwnsPrimaryDataSource { get; set; } = true;

    // #5898: the data source handed to Connection(NpgsqlDataSource), kept so that a later
    // ConfigureNpgsqlDataSourceBuilder can rebuild the factory around it rather than discard it.
    private NpgsqlDataSource? _suppliedDataSource;
    private readonly List<Type> _compiledQueryTypes = new();

    /// <summary>
    /// Registry of custom projection storage factories, keyed by aggregate document type.
    /// Used by EF Core projections to substitute Marten document storage with DbContext-based storage.
    /// </summary>
    [IgnoreDescription]
    public Dictionary<Type, Func<IQuerySession, string, object>> CustomProjectionStorageProviders { get; } = new();

    /// <summary>
    /// Builds the similarity-search API a session exposes through
    /// <see cref="JasperFx.Events.Documents.IDocumentReadOperations.Search" />. Null until an optional
    /// package supplies one — <c>Marten.PgVector</c>'s <c>UsePgVector()</c> is the only one today.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The seam exists because vector search ships in an optional package while the contract it
    /// satisfies is reached from core Marten's session (jasperfx#842). Core Marten can name
    /// <see cref="JasperFx.Events.Vectors.IDocumentSearchOperations" /> — it lives in JasperFx.Events,
    /// which Marten already references — but it cannot name pgvector's implementation without taking a
    /// dependency on the extension package, which is backwards. So core holds the hole and the package
    /// fills it, the same shape <see cref="CustomProjectionStorageProviders" /> uses for EF Core.
    /// </para>
    /// <para>
    /// Deliberately a factory over the session rather than a single instance: a search needs the
    /// session's tenant, its database and its serializer, and a store-wide singleton would have none of
    /// them.
    /// </para>
    /// </remarks>
    [IgnoreDescription]
    public Func<IQuerySession, JasperFx.Events.Vectors.IDocumentSearchOperations>? SearchOperations { get; set; }

    private int _applyChangesLockId = 4004;
    private bool _shouldApplyChangesOnStartup = false;
    private bool _shouldAssertDatabaseMatchesConfigurationOnStartup = false;
    private readonly ProjectionOptions _projections;
    private readonly StorageFeatures _storage;
    private Action<IDatabaseCreationExpressions>? _createDatabases;
    private readonly IProviderGraph _providers;
    private readonly AdvancedOptions _advanced;
    private readonly EventGraph _eventGraph;
    private readonly LinqParsing _linq;
    private int _updateBatchSize = 500;
    private TenantIdStyle? _tenantIdStyle;

    IReadOnlyEventStoreOptions IReadOnlyStoreOptions.Events => EventGraph;

    IReadOnlyLinqParsing IReadOnlyStoreOptions.Linq => Linq;

    private int _commandTimeout = DefaultTimeout;

    /// <summary>
    ///     The store-wide command timeout in seconds. Defaults to <see cref="DefaultTimeout" />, and is raised
    ///     from the connection string passed to <see cref="Connection(string)" /> when there is one.
    /// </summary>
    /// <remarks>
    ///     #5269: under multi-database tenancy there is no single connection string, so this never picked one up
    ///     and every batch ran at the 5 second default no matter what the shard connection strings said. When
    ///     this property has not been set explicitly — neither by you nor by <see cref="Connection(string)" /> —
    ///     the effective timeout now comes from the connection string of the database the session is actually
    ///     working against, via <see cref="IMartenDatabase.ConfiguredCommandTimeout" />. Setting it explicitly
    ///     still wins store-wide, and <see cref="Services.SessionOptions.Timeout" /> still wins per session.
    /// </remarks>
    public int CommandTimeout
    {
        get => _commandTimeout;
        set
        {
            _commandTimeout = value;
            CommandTimeoutIsExplicit = true;
        }
    }

    /// <summary>
    ///     True once <see cref="CommandTimeout" /> has been given a value deliberately, so per-database
    ///     resolution knows not to override it.
    /// </summary>
    internal bool CommandTimeoutIsExplicit { get; private set; }

    // Service provider from DI — set during store construction so sessions can resolve ancillary stores
    internal IServiceProvider? Services { get; set; }

    // This is used to move logging into the >v7 async daemon
    internal ILoggerFactory? LogFactory { get; set; }

    // This is used mostly for testing to provide *some* sort of logging
    // within the async daemon
    internal ILogger? DotNetLogger { get; set; }

    /// <summary>
    ///     Document type + regConfig pairs already warned about in #5425's unindexed full text fallback.
    /// </summary>
    /// <remarks>
    ///     Per store rather than a static, so the warning fires once for a given store instead of once
    ///     per process — which would make it depend on which store happened to be built first, and would
    ///     be untestable.
    /// </remarks>
    internal ConcurrentDictionary<(Type, string), bool> WarnedFullTextFallbacks { get; } = new();

    /// <summary>
    ///     Configure Marten to create databases for tenants in case databases do not exist or need to be dropped & re-created.
    /// You will need to also use the ApplyAllDatabaseChangesOnStartup() option when configuring Marten to make this function correctly
    /// </summary>
    /// <remarks>Creating and dropping databases requires the CREATEDB privilege</remarks>
    public void CreateDatabasesForTenants(Action<IDatabaseCreationExpressions> configure)
    {
        CreateDatabases = configure ?? throw new ArgumentNullException(nameof(configure));
    }

    /// <summary>
    ///     Sets custom `NpgsqlDataSource` factory to manage database connections
    /// </summary>
    /// <remarks>
    ///     Marten keeps this factory whatever is configured after it. Builder configuration registered with
    ///     <see cref="ConfigureNpgsqlDataSourceBuilder"/> (pgvector, PostGIS, NodaTime, the DCB HStore mode) only
    ///     reaches the data sources this factory builds if the factory itself builds them from
    ///     <c>NpgsqlDataSourceBuilder</c>s configured the same way.
    /// </remarks>
    /// <param name="dataSourceFactory"></param>
    /// <param name="connectionString"></param>
    public void DataSourceFactory(INpgsqlDataSourceFactory dataSourceFactory, string? connectionString = null)
    {
        // A factory chosen here replaces any data source supplied earlier; Connection(NpgsqlDataSource)
        // records its own afterwards.
        _suppliedDataSource = null;
        _dataSourceFactoryWasSupplied = true;
        NpgsqlDataSourceFactory = dataSourceFactory;

        if (_tenancy == null && connectionString != null)
            Connection(connectionString);
    }

    /// <summary>
    ///     Supply the connection string to the Postgresql database
    /// </summary>
    /// <param name="connectionString"></param>
    public void Connection(string connectionString)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);

            // Note this counts as explicit even when the connection string is silent, because the builder
            // hands back Npgsql's own 30 second default rather than nothing. Preserving that is deliberate:
            // it is what a single-database store has always run at, and #5269 is about the multi-database
            // case, where this method never runs at all.
            if (builder.CommandTimeout > 0)
                CommandTimeout = builder.CommandTimeout;
        }
        catch (Exception)
        {
            // Just swallow this one
        }

        _tenancy = new Lazy<ITenancy>(() =>
        {
            var dataSource = NpgsqlDataSourceFactory.Create(connectionString);

            // #4862: this Lazy resolves on the first Tenancy access — during DocumentStore
            // construction, after all user configuration has run — so the partitioning flag
            // is settled by the time we choose. With per-tenant event partitioning on a
            // plain single-database setup, swap in the tenancy whose usage descriptor
            // surfaces the Marten-managed tenant list (TenantIds) so per-tenant agent
            // distribution has tenants to fan out to. A user-supplied ITenancy — set via
            // the Tenancy property or any of the MultiTenanted* helpers — replaces this
            // Lazy wholesale and is never touched by this swap.
            return Events.UseTenantPartitionedEvents
                ? new TenantPartitionedSingleDatabaseTenancy(dataSource, this)
                : new DefaultTenancy(dataSource, this);
        });
    }


    /// <summary>
    ///     Supply a mechanism for resolving an NpgsqlConnection object based on the NpgsqlDataSource
    /// </summary>
    /// <remarks>
    ///     When doing that you need to handle data source disposal.
    /// </remarks>
    /// <param name="dataSource"></param>
    public void Connection(NpgsqlDataSource dataSource)
    {
        // #4874: an externally-supplied data source is owned by the caller ("you need to handle
        // data source disposal" — see the remarks on this method / Connection overloads). Marten
        // must NOT dispose it on store/database teardown: disposing an NpgsqlDataSource aborts every
        // physical connection rented from it, so if the caller shares one across stores (or keeps
        // using it), a Marten teardown pulls the socket out from under an in-flight operation.
        OwnsPrimaryDataSource = false;

        DataSourceFactory(
            new SingleNpgsqlDataSourceFactory(
                NpgsqlDataSourceBuilderFactory,
                dataSource
            ),
            dataSource.ConnectionString
        );

        // The factory above is Marten's own wrapper around the supplied data source, not a custom one
        _dataSourceFactoryWasSupplied = false;
        _suppliedDataSource = dataSource;
    }

    /// <summary>
    ///     Supply a mechanism for resolving an NpgsqlConnection object based on the NpgsqlDataSource
    /// </summary>
    /// <remarks>
    ///     When doing that you need to handle data source disposal. <paramref name="dataSourceBuilderFactory"/>
    ///     creates the builder for every other data source Marten builds (tenant databases, for example); the
    ///     configuration registered with <see cref="ConfigureNpgsqlDataSourceBuilder"/>, before or after this call,
    ///     is still applied on top of it.
    /// </remarks>
    /// <param name="dataSourceBuilderFactory"></param>
    /// <param name="dataSource"></param>
    public void Connection(
        Func<string, NpgsqlDataSourceBuilder> dataSourceBuilderFactory,
        NpgsqlDataSource dataSource
    )
    {
        // #6191: replace only the base builder, never the configuration composed on top of it
        _suppliedNpgsqlDataSourceBuilderFactory = dataSourceBuilderFactory ?? throw new ArgumentNullException(nameof(dataSourceBuilderFactory));

        Connection(dataSource);
    }

    /// <summary>
    ///     Apply additional configuration to every NpgsqlDataSourceBuilder created by Marten,
    ///     including those for tenant databases. Use this to register Npgsql plugins like
    ///     UseVector() (pgvector), UseNodaTime(), UseNetTopologySuite(), etc.
    /// </summary>
    /// <param name="configure">Action applied to each NpgsqlDataSourceBuilder before Build() is called</param>
    public void ConfigureNpgsqlDataSourceBuilder(Action<NpgsqlDataSourceBuilder> configure)
    {
        if (configure == null) throw new ArgumentNullException(nameof(configure));

        _npgsqlDataSourceBuilderConfigurations.Add(configure);

        // #6188: a factory the caller supplied through DataSourceFactory() is theirs, and stays
        if (_dataSourceFactoryWasSupplied) return;

        // Rebuild the data source factory so that no data source built (and cached) before this
        // configuration was added is handed out.
        //
        // #5898: but never by discarding a data source the caller supplied. Replacing it with a
        // DefaultNpgsqlDataSourceFactory made Marten build a second data source from the supplied one's
        // ConnectionString, which Npgsql has stripped of its password -- "No password has been provided"
        // -- and which in any case is not the data source the caller configured (auth callbacks, type
        // mappings, pool settings). DcbStorageMode = HStore calls this, so Connection(dataSource)
        // followed by HStore mode failed at the first connection. The updated builder factory still
        // applies to any other connection string, a tenant database for instance.
        NpgsqlDataSourceFactory = _suppliedDataSource != null
            ? new SingleNpgsqlDataSourceFactory(NpgsqlDataSourceBuilderFactory, _suppliedDataSource)
            : new DefaultNpgsqlDataSourceFactory(NpgsqlDataSourceBuilderFactory);
    }

    /// <summary>
    ///     Override the JSON serialization by ISerializer type
    /// </summary>
    /// <param name="serializer"></param>
    public void Serializer(ISerializer serializer)
    {
        applyV9SerializerDefaults(serializer);
        setSerializer(serializer);
    }

    private void setSerializer(ISerializer serializer)
    {
        _serializer = serializer;

        // Reapply any serialization addons
        foreach (var configure in SerializationConfigurations)
        {
            configure(_serializer);
        }
    }

    /// <summary>
    ///     Configure the System.Text.Json serializer settings
    /// </summary>
    /// <param name="enumStorage">Enum storage style</param>
    /// <param name="casing">Casing style to be used in serialization</param>
    public void UseSystemTextJsonForSerialization(
        EnumStorage enumStorage = EnumStorage.AsInteger,
        Casing casing = Casing.Default,
        Action<JsonSerializerOptions>? configure = null)
        => UseSystemTextJsonForSerialization(null, enumStorage, casing, configure);

    /// <summary>
    ///     Configure the System.Text.Json serializer settings
    /// </summary>
    /// <param name="options">The base settings.</param>
    /// <param name="enumStorage">Enum storage style</param>
    /// <param name="casing">Casing style to be used in serialization</param>
    public void UseSystemTextJsonForSerialization(
        JsonSerializerOptions? options,
        EnumStorage enumStorage = EnumStorage.AsInteger,
        Casing casing = Casing.Default,
        Action<JsonSerializerOptions>? configure = null)
    {
        // Fully qualified because Weasel 9.30.0 lifted the STJ serializer shared by Polecat and
        // Fisher into Weasel.Core under the same simple name (weasel#559). Marten's own
        // SystemTextJsonSerializer is public API with Marten-specific behaviour, so it stays the one
        // this method builds.
        var serializer = new Marten.Services.SystemTextJsonSerializer(options)
        {
            EnumStorage = enumStorage, Casing = casing,
        };

        // The V9 default goes on first so the caller's configure can still override it
        applyV9SerializerDefaults(serializer);

        if (configure is not null)
            serializer.Configure(configure);

        setSerializer(serializer);
    }

    /// <summary>
    ///     Override the JSON serialization by an ISerializer of type "T"
    /// </summary>
    /// <typeparam name="T">The ISerializer type</typeparam>
    public void Serializer<T>() where T : ISerializer, new()
    {
        _serializer = new T();
        applyV9SerializerDefaults(_serializer);
        foreach (var configuration in SerializationConfigurations)
        {
            configuration(_serializer);
        }
    }

    /// <summary>
    ///     Reset every <see cref="StoreOptions"/> default that Marten 9 flipped from its V8
    ///     value back to the V8 value. Intended as a migration-path escape hatch — call
    ///     this first and add your own overrides afterward.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     Affected settings (see <c>docs/migration-guide.md</c> for the per-setting rationale
    ///     and linked option documentation):
    ///     <list type="bullet">
    ///       <item><see cref="EventGraph.AppendMode"/> &rarr; <see cref="EventAppendMode.Rich"/></item>
    ///       <item><see cref="EventGraph.UseIdentityMapForAggregates"/> &rarr; <c>false</c></item>
    ///       <item><see cref="EventGraph.EnableBigIntEvents"/> &rarr; <c>false</c></item>
    ///       <item><see cref="DisableNpgsqlLogging"/> &rarr; <c>false</c></item>
    ///     </list>
    ///     </para>
    ///     <para>
    ///     <b>NOT covered by this method</b> (require explicit follow-up):
    ///     <list type="bullet">
    ///       <item>
    ///         <b>Serializer.</b> The V9 default is <see cref="SystemTextJsonSerializer"/>. To
    ///         restore the V8 default, add the <c>Marten.Newtonsoft</c> NuGet package and
    ///         call <c>opts.UseNewtonsoftForSerialization()</c> yourself.
    ///       </item>
    ///       <item>
    ///         <b>Injected <c>IDocumentSession</c> default.</b> V9 defaults to lightweight
    ///         sessions when using <c>AddMarten()</c>. Call
    ///         <c>services.AddMarten(...).UseIdentitySessions()</c> on the DI builder to
    ///         restore the V8 identity-map behavior; <see cref="StoreOptions"/> alone
    ///         cannot reach the DI session factory.
    ///       </item>
    ///     </list>
    ///     </para>
    /// </remarks>
    public void RestoreV8Defaults()
    {
        Events.AppendMode = EventAppendMode.Rich;
        Events.EnableAdvancedAsyncTracking = false;
        Events.UseIdentityMapForAggregates = false;
        Events.EnableBigIntEvents = false;
        DisableNpgsqlLogging = false;
    }

    /// <summary>
    ///     Put back every <see cref="StoreOptions"/> default that Marten 10 flipped from its V9
    ///     value. The single opt-out for the 10.0 default flips, the way
    ///     <see cref="RestoreV8Defaults"/> was for 9.0. Call it first and add your own overrides
    ///     afterward.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     This does not call <see cref="RestoreV8Defaults"/>; chain the two to go back two majors.
    ///     </para>
    ///     <para>
    ///     Every 10.0 default flip must be restored here and listed in the 10.0 section of
    ///     <c>docs/migration-guide.md</c>; <c>RestoreV9DefaultsTests</c> pins each one.
    ///     Restored settings:
    ///     <list type="bullet">
    ///       <item><see cref="EventGraph.EnableExtendedProgressionTracking"/> &rarr; <c>false</c></item>
    ///       <item><see cref="EventGraph.DcbConflictScope"/> &rarr; <c>DcbConflictScope.TagValue</c></item>
    ///       <item>
    ///         <c>GateSideEffectsBehindPriorVersion</c> &rarr; <c>false</c> on every registered
    ///         projection (JasperFx 3.0 turned it on, jasperfx#1075). JasperFx has no store-wide
    ///         switch, so this is applied when the store is built and overrides a projection's own
    ///         value; to keep the gate on for one projection, do not call this method.
    ///       </item>
    ///       <item><see cref="EventGraph.EnableEventSkippingInProjectionsOrSubscriptions"/> &rarr; <c>false</c></item>
    ///       <item>
    ///         <see cref="OpenTelemetryOptions.EnableEventCounters"/> and
    ///         <see cref="OpenTelemetryOptions.EnableFetchForWritingMetrics"/> &rarr; <c>false</c>
    ///       </item>
    ///       <item>
    ///         System.Text.Json <c>AllowOutOfOrderMetadataProperties</c> &rarr; <c>false</c>, on the serializer
    ///         Marten builds and on one you pass to <see cref="Serializer(ISerializer)"/>, whichever is
    ///         configured first. A <c>configure</c> callback given to
    ///         <see cref="UseSystemTextJsonForSerialization(EnumStorage, Casing, Action{JsonSerializerOptions})"/>
    ///         still wins.
    ///       </item>
    ///       <item><see cref="EventGraph.EnableSideEffectsOnInlineProjections"/> &rarr; <c>false</c></item>
    ///       <item>
    ///         <c>Projections.Errors.ApplyErrors</c> and <c>Projections.Errors.SerializationErrors</c> &rarr;
    ///         <c>Skip</c> (marten#6003). Marten 10 parks a failing identity, and pauses the shard where it can't park.
    ///       </item>
    ///       <item>
    ///         <see cref="EventGraph.EnableStrictStreamIdentityEnforcement"/> &rarr; <c>false</c>. In Marten 10 it
    ///         follows <see cref="EventGraph.UseArchivedStreamPartitioning"/> unless you set it; in 9.x it was off
    ///         until you turned it on yourself, even with partitioning on. <see cref="EventGraph.UseArchivedStreamPartitioning"/>
    ///         itself is off by default in both, so there is nothing to restore for it.
    ///       </item>
    ///     </list>
    ///     </para>
    ///     <para>
    ///     Event metadata, document metadata and <see cref="DocumentMapping.StartIndexesByTenantId"/> are not
    ///     listed because 10.0 kept their Marten 9 defaults (#6144): all off, so there is nothing to restore.
    ///     </para>
    /// </remarks>
    public void RestoreV9Defaults()
    {
        V9DefaultsRestored = true;

        Events.EnableExtendedProgressionTracking = false;
        Events.DcbConflictScope = DcbConflictScope.TagValue;
        Events.EnableEventSkippingInProjectionsOrSubscriptions = false;
        Events.EnableSideEffectsOnInlineProjections = false;
        // 9.x: strict identity did not follow UseArchivedStreamPartitioning
        Events.EnableStrictStreamIdentityEnforcement = false;

        OpenTelemetry.EnableEventCounters = false;
        OpenTelemetry.EnableFetchForWritingMetrics = false;

        // marten#6003: skip a failing event (and dead-letter it) instead of parking its identity or pausing
        Projections.Errors.SkipApplyErrors = true;
        Projections.Errors.SkipSerializationErrors = true;

        if (_serializer != null)
        {
            applyV9SerializerDefaults(_serializer);
        }
    }

    /// <summary>
    ///     Set by <see cref="RestoreV9Defaults"/>. Read by the defaults that are decided later than the call:
    ///     the serializer and the side-effect gate.
    /// </summary>
    internal bool V9DefaultsRestored { get; private set; }

    private void applyV9SerializerDefaults(ISerializer serializer)
    {
        if (V9DefaultsRestored && serializer is Marten.Services.SystemTextJsonSerializer stj)
        {
            stj.Configure(o => o.AllowOutOfOrderMetadataProperties = false);
        }
    }

    internal void ApplyRestoredV9SideEffectGate()
    {
        if (!V9DefaultsRestored) return;

        foreach (var projection in Projections.All.OfType<ProjectionBase>())
        {
            projection.GateSideEffectsBehindPriorVersion = false;
        }
    }

    /// <summary>
    ///     Replace the Marten logging strategy
    /// </summary>
    /// <param name="logger"></param>
    public void Logger(IMartenLogger logger)
    {
        _logger = logger;
    }



    internal void ApplyConfiguration()
    {
        ApplyRestoredV9SideEffectGate();

        // 9.0: BuildAllMappings is no longer called here (#4303). Mappings
        // are now materialized lazily on first MappingFor(type) call, with
        // CompileAndValidate moved into that path. This removes a meaningful
        // chunk of cold start proportional to the number of registered
        // document types. Behavioral shift: configuration errors that used
        // to throw at AddMarten now surface on the first session touching
        // the affected type. Callers that genuinely need every mapping
        // materialized (codegen, full schema migration, type-enumeration
        // APIs) should call Storage.BuildAllMappings() explicitly.
        // The identity is named instead of discovered: DeadLetterEvent is ours, nothing in a
        // consumer's code mentions its Id, and a trimmed build therefore has no Id member left to
        // find - so every schema operation on an event store threw InvalidDocumentException.
        Schema.For<DeadLetterEvent>().Identity(x => x.Id).DatabaseSchemaName(Events.DatabaseSchemaName)
            .SingleTenanted();

        // Validate any mappings that were already materialized during
        // configuration (Schema.For<T>() with eager builder customization
        // doesn't add to _documentMappings, but custom code may).
        foreach (var mapping in Storage.AllDocumentMappings)
            mapping.CompileAndValidate();
    }

    internal void applyPolicies(DocumentMapping mapping)
    {
        foreach (var policy in _policies)
            policy.Apply(mapping);
    }

    internal void applyPostPolicies(DocumentMapping mapping)
    {
        foreach (var policy in _postPolicies)
        {
            policy.Apply(mapping);
        }
    }

    /// <summary>
    ///     Validate that minimal options to initialize a document store have been specified
    /// </summary>
    internal void Validate()
    {
        if (_tenancy == null)
        {
            throw new InvalidOperationException(
                NoConnectionMessage);
        }

        // #4596: per-tenant partitioning wires the tenant-specific sequence
        // pick into the QuickAppendEventFunction code path only. Rich append
        // goes through RichEventAppender / RichEventStorage which assigns
        // sequences ahead of time from a shared sequence reader, so it cannot
        // honor a per-tenant sequence choice. Reject the combination at config
        // time rather than failing opaquely on the first append.
        if (Events.UseTenantPartitionedEvents && Events.AppendMode == EventAppendMode.Rich)
        {
            throw new InvalidOperationException(
                "Events.UseTenantPartitionedEvents requires a quick append mode " +
                "(EventAppendMode.Quick or EventAppendMode.QuickWithServerTimestamps). " +
                "EventAppendMode.Rich is explicitly out of scope for per-tenant " +
                "partitioning (see https://github.com/JasperFx/marten/issues/4596). " +
                "Either change Events.AppendMode to a quick variant, or clear " +
                "Events.UseTenantPartitionedEvents.");
        }

        // #4596 Session 1: per-tenant partitioning requires conjoined tenancy on the
        // event store — there's nothing to partition by if every event lives in the
        // default tenant. Mirrors the document-side MartenManagedTenantListPartitions
        // policy which already skips Single-tenancy mappings.
        if (Events.UseTenantPartitionedEvents && Events.TenancyStyle != TenancyStyle.Conjoined)
        {
            throw new InvalidOperationException(
                "Events.UseTenantPartitionedEvents requires Events.TenancyStyle = " +
                "TenancyStyle.Conjoined. Per-tenant partitioning has nothing to slice " +
                "by when every event lives in the default tenant.");
        }

        // #4596 Session 1: archived-stream partitioning slices mt_events / mt_streams
        // by the `is_archived` column via the existing `archiving.PartitionByListValues()`
        // path. Per-tenant partitioning would need to slice by `tenant_id` on the same
        // tables. Sub-partitioning (archive within tenant, or tenant within archive)
        // is a future deliverable — reject the combination at config time rather than
        // emitting a half-coherent schema.
        if (Events.UseTenantPartitionedEvents && Events.UseArchivedStreamPartitioning)
        {
            throw new InvalidOperationException(
                "Events.UseTenantPartitionedEvents currently cannot be combined with " +
                "Events.UseArchivedStreamPartitioning. Sub-partitioning mt_events / mt_streams " +
                "by both tenant_id and is_archived is a planned follow-up (see " +
                "https://github.com/JasperFx/marten/issues/4596). Archived-stream partitioning is " +
                "off by default; remove the explicit Events.UseArchivedStreamPartitioning = true.");
        }

        // #4596 Session 1: per-tenant event partitioning re-uses Marten's existing
        // ManagedListPartitions machinery via the `mt_tenant_partitions` lookup
        // table. The EventsTable / StreamsTable schema needs the same
        // ManagedListPartitions instance the document-partitioning path uses, so
        // auto-create it here when the flag is on and the user hasn't already
        // called `Policies.PartitionMultiTenantedDocumentsUsingMartenManagement`
        // themselves. Mirrors the user-facing helper but skips registering the
        // policy that would partition every multi-tenanted document — opting in
        // to per-tenant events doesn't implicitly opt in document tables.
        if (Events.UseTenantPartitionedEvents && TenantPartitions == null)
        {
            _ = new Schema.MartenManagedTenantListPartitions(this, schemaName: null);
        }

        // #5684: tables registered through Storage.PartitionPerTenant()
        Storage.ApplyTenantPartitioning(TenantPartitions);
    }

    /// <summary>
    ///     Opt into a multi-tenancy per database strategy where all databases
    ///     are on the same Postgresql server instance
    /// </summary>
    /// <param name="masterConnectionString"></param>
    /// <returns></returns>
    public void MultiTenantedWithSingleServer(
        string masterConnectionString,
        Action<ISingleServerMultiTenancy>? configure = null
    )
    {
        Advanced.DefaultTenantUsageEnabled = false;

        _tenancy = new Lazy<ITenancy>(() =>
        {
            var tenancy =
                new SingleServerMultiTenancy(
                    NpgsqlDataSourceFactory,
                    masterConnectionString,
                    this
                );

            configure?.Invoke(tenancy);

            return tenancy;
        });
    }

    /// <summary>
    ///     Opt into multi-tenancy per database strategy where all the
    ///     databases and tenants have to be statically configured at
    ///     bootstrapping time
    /// </summary>
    /// <param name="configure"></param>
    public void MultiTenantedDatabases(Action<IStaticMultiTenancy> configure)
    {
        Advanced.DefaultTenantUsageEnabled = false;

        _tenancy = new Lazy<ITenancy>(() =>
        {
            var tenancy = new StaticMultiTenancy(NpgsqlDataSourceFactory, this);

            configure(tenancy);

            return tenancy;
        });
    }

    public class PoliciesExpression
    {
        private readonly StoreOptions _parent;

        public PoliciesExpression(StoreOptions parent)
        {
            _parent = parent;
        }

        /// <summary>
        ///     Add a pre-built Marten document policy
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns></returns>
        public PoliciesExpression OnDocuments<T>() where T : IDocumentPolicy, new()
        {
            return OnDocuments(new T());
        }

        /// <summary>
        ///     Add a pre-built Marten document policy
        /// </summary>
        /// <param name="policy"></param>
        /// <returns></returns>
        public PoliciesExpression OnDocuments(IDocumentPolicy policy)
        {
            _parent._policies.Insert(0, policy);
            return this;
        }

        /// <summary>
        ///     Apply configuration to the persistence of all Marten document
        ///     types
        /// </summary>
        /// <param name="configure"></param>
        /// <returns></returns>
        public PoliciesExpression ForAllDocuments(Action<DocumentMapping> configure)
        {
            return OnDocuments(new LambdaDocumentPolicy(configure));
        }

        /// <summary>
        ///     Unless explicitly marked otherwise, all documents should
        ///     use conjoined multi-tenancy
        /// </summary>
        /// <returns></returns>
        public PoliciesExpression AllDocumentsAreMultiTenanted()
        {
            return ForAllDocuments(mapping =>
            {
                if (mapping.DocumentType.HasAttribute<SingleTenantedAttribute>())
                    return;
                if (mapping.DocumentType == typeof(DeadLetterEvent))
                    return;
                mapping.TenancyStyle = TenancyStyle.Conjoined;
            });
        }

        /// <summary>
        ///     Unless explicitly marked otherwise, all documents should
        ///     use conjoined multi-tenancy and opt into using user defined
        ///     PostgreSQL table partitioning.
        /// </summary>
        /// <param name="configure">Customize the table partitioning on the tenant id</param>
        /// <returns></returns>
        /// <remarks>
        ///     Uses <see cref="PrimaryKeyTenancyOrdering.TenantId_Then_Id"/>, the same primary key as the per-document
        ///     <c>MultiTenantedWithPartitioning()</c>. Before Marten 10 this overload used
        ///     <see cref="PrimaryKeyTenancyOrdering.Id_Then_TenantId"/>; to keep that primary key, use the overload that
        ///     takes a <see cref="PrimaryKeyTenancyOrdering"/> parameter.
        /// </remarks>
        public PoliciesExpression AllDocumentsAreMultiTenantedWithPartitioning(Action<PartitioningExpression> configure) =>
            AllDocumentsAreMultiTenantedWithPartitioning(configure, PrimaryKeyTenancyOrdering.TenantId_Then_Id);

        /// <summary>
        ///     Unless explicitly marked otherwise, all documents should
        ///     use conjoined multi-tenancy and opt into using user defined
        /// PostgreSQL table partitioning
        /// </summary>
        /// <param name="configure">Customize the table partitioning on the tenant id</param>
        /// <param name="primaryKeyTenancyOrdering"> Customize the primary key tenancy ordering
        /// </param>
        /// <returns></returns>
        public PoliciesExpression AllDocumentsAreMultiTenantedWithPartitioning(Action<PartitioningExpression> configure, PrimaryKeyTenancyOrdering primaryKeyTenancyOrdering) =>
            ForAllDocuments(mapping =>
            {
                if (mapping.DocumentType == typeof(DeadLetterEvent))
                    return;
                if (mapping.DocumentType.HasAttribute<SingleTenantedAttribute>())
                    return;

                mapping.PrimaryKeyTenancyOrdering = primaryKeyTenancyOrdering;

                mapping.TenancyStyle = TenancyStyle.Conjoined;
                var expression = new PartitioningExpression(mapping, [TenantIdColumn.Name]);
                configure(expression);
            });

        /// <summary>
        /// Add table partitioning to all document table storage that is configured as using conjoined
        /// multi-tenancy
        /// </summary>
        /// <param name="configure"></param>
        /// <returns></returns>
        public PoliciesExpression PartitionMultiTenantedDocuments(Action<PartitioningExpression> configure)
        {
            return PostConfiguration(mapping =>
            {
                if (mapping.TenancyStyle == TenancyStyle.Single)
                    return;

                var expression = new PartitioningExpression(mapping, [TenantIdColumn.Name]);
                configure(expression);
            });
        }

        /// <summary>
        /// Use Marten-managed per-tenant table partitions for all multi-tenanted document types.
        /// The tenant id to partition suffix mapping is controlled by an "mt_tenant_partitions" table
        /// that Marten will place in your PostgreSQL database
        /// </summary>
        /// <param name="schemaName"></param>
        /// <returns></returns>
        public PoliciesExpression PartitionMultiTenantedDocumentsUsingMartenManagement(string schemaName)
        {
            var policy = new MartenManagedTenantListPartitions(_parent, schemaName);

            _parent.Storage.Add(policy.Partitions);

            _parent._postPolicies.Add(policy);

            return this;
        }

        internal PoliciesExpression PostConfiguration(Action<DocumentMapping> action)
        {
            _parent._postPolicies.Add(new LambdaDocumentPolicy(action));
            return this;
        }

        /// <summary>
        ///     Unless explicitly marked otherwise, all documents should
        ///     be soft-deleted
        /// </summary>
        /// <returns></returns>
        public PoliciesExpression AllDocumentsSoftDeleted()
        {
            return ForAllDocuments(_ => _.DeleteStyle = DeleteStyle.SoftDelete);
        }

        /// <summary>
        /// Unless explicitly marked otherwise, all document types should
        /// be soft-deleted and use partitioning based on its deletion status
        /// </summary>
        /// <returns></returns>
        /// <exception cref="NotImplementedException"></exception>
        public PoliciesExpression AllDocumentsSoftDeletedWithPartitioning()
        {
            return ForAllDocuments(_ =>
            {
                _.PartitionByDeleted();
                _.DeleteStyle = DeleteStyle.SoftDelete;
            });
        }

        /// <summary>
        ///     Turn off the informational metadata columns
        ///     in storage like the last modified, version, and
        ///     dot net type for leaner storage
        /// </summary>
        public PoliciesExpression DisableInformationalFields()
        {
            return ForAllDocuments(x =>
            {
                x.Metadata.LastModified.Enabled = false;
                x.Metadata.DotNetType.Enabled = false;
                x.Metadata.Version.Enabled = false;
            });
        }

        /// <summary>
        ///     All document types will have optimistic concurrency checks
        /// </summary>
        /// <returns></returns>
        public PoliciesExpression AllDocumentsEnforceOptimisticConcurrency()
        {
            return ForAllDocuments(x =>
            {
                x.UseOptimisticConcurrency = true;
            });
        }


    }

    /// <summary>
    /// Multi-tenancy strategy where the tenant database connection strings are defined in a table
    /// named "mt_tenant_databases"
    /// </summary>
    /// <param name="connectionString">A connection string to the database that will hold the tenant database lookup table </param>
    /// <param name="schemaName">If specified, override the schema name where the tenant database lookup table wil be</param>
    public void MultiTenantedDatabasesWithMasterDatabaseTable(string connectionString, string? schemaName = "public")
    {
        var tenancy = new MasterTableTenancy(this, connectionString, schemaName);
        Advanced.DefaultTenantUsageEnabled = false;
        Tenancy = tenancy;
    }

    /// <summary>
    /// Multi-tenancy strategy where the tenant database connection strings are defined in a table
    /// named "mt_tenant_databases"
    /// </summary>
    /// <param name="configure"></param>
    public void MultiTenantedDatabasesWithMasterDatabaseTable(Action<MasterTableTenancyOptions> configure)
    {
        var configuration = new MasterTableTenancyOptions();
        configure(configuration);

        // TODO -- remove this when we figure out how to use the DI data source
        if (configuration.ConnectionString.IsEmpty() && configuration.DataSource == null)
        {
            throw new ArgumentOutOfRangeException(nameof(configure),
                $"Either an {nameof(MasterTableTenancyOptions.ConnectionString)} or {nameof(MasterTableTenancyOptions.DataSource)} must be supplied");
        }

        var tenancy = new MasterTableTenancy(this, configuration);
        Advanced.DefaultTenantUsageEnabled = false;
        Tenancy = tenancy;
    }

    /// <summary>
    /// Configure sharded multi-tenancy where tenants are distributed across a pool of databases
    /// with conjoined tenancy and native PG list partitioning per tenant within each database.
    /// </summary>
    public void MultiTenantedWithShardedDatabases(Action<ShardedTenancyOptions> configure)
    {
        var configuration = new ShardedTenancyOptions();
        configure(configuration);

        if (configuration.ConnectionString.IsEmpty() && configuration.DataSource == null)
        {
            throw new ArgumentOutOfRangeException(nameof(configure),
                $"Either a {nameof(ShardedTenancyOptions.ConnectionString)} or {nameof(ShardedTenancyOptions.DataSource)} must be supplied");
        }

        // Set up conjoined tenancy + managed partitioning
        Policies.AllDocumentsAreMultiTenanted();
        Events.TenancyStyle = TenancyStyle.Conjoined;
        Policies.PartitionMultiTenantedDocumentsUsingMartenManagement(configuration.PartitionSchemaName);

        var tenancy = new ShardedTenancy(this, configuration);
        Advanced.DefaultTenantUsageEnabled = false;
        Tenancy = tenancy;
    }

    IDocumentSchemaResolver IReadOnlyStoreOptions.Schema => this;

    string IDocumentSchemaResolver.EventsSchemaName => Events.DatabaseSchemaName;
    internal MartenManagedTenantListPartitions? TenantPartitions { get; set; }

    string IDocumentSchemaResolver.For<TDocument>(bool qualified)
    {
        var docType = ((IReadOnlyStoreOptions)this).FindOrResolveDocumentType(typeof(TDocument));
        return qualified ? docType.TableName.QualifiedName : docType.TableName.Name;
    }

    public string For(Type documentType, bool qualified = true)
    {
        var docType = ((IReadOnlyStoreOptions)this).FindOrResolveDocumentType(documentType);
        return qualified ? docType.TableName.QualifiedName : docType.TableName.Name;
    }

    string IDocumentSchemaResolver.ForEvents(bool qualified)
    {
        return qualified ? _eventGraph.Table.QualifiedName : _eventGraph.Table.Name;
    }

    string IDocumentSchemaResolver.ForStreams(bool qualified)
    {
        return qualified ? _eventGraph.StreamsTable.QualifiedName : _eventGraph.StreamsTable.Name;
    }

    string IDocumentSchemaResolver.ForEventProgression(bool qualified)
    {
        return qualified ? _eventGraph.ProgressionTable.QualifiedName : _eventGraph.ProgressionTable.Name;
    }

    internal void ApplyMetricsIfAny()
    {
        OpenTelemetry.ApplyDefaultMetrics();

        if (OpenTelemetry.Applications.Count > 0)
        {
            var logger = DotNetLogger ?? LogFactory?.CreateLogger<MartenCommitMetrics>() ?? NullLogger<MartenCommitMetrics>.Instance;
            var metrics = new MartenCommitMetrics(logger, OpenTelemetry);
            Listeners.Add(metrics);
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    OptionsDescription IDescribeMyself.ToDescription()
    {
        var options = new OptionsDescription(this);

        // var set = options.AddChildSet("Document Types");
        // foreach (var mapping in Storage.AllDocumentMappings)
        // {
        //     set.Rows.Add(new OptionsDescription(mapping));
        // }

        /*
    │   ├── Alias: day
           │   ├── Casing: Default
           │   ├── CodeGen: Marten.Schema.DocumentCodeGen
           │   ├── DatabaseSchemaName: cli
           │   ├── DdlTemplate: None
           │   ├── DeleteStyle: Remove
           │   ├── DisablePartitioningIfAny: False
           │   ├── DocumentType: DaemonTests.Aggregations.Day
           │   ├── EnumStorage: AsInteger
           │   ├── HiloSettings: None
           │   ├── IdMember: Int32 Id
           │   ├── IdStrategy: Marten.Schema.Identity.Sequences.HiloIdGeneration
           │   ├── IdType: int
           │   ├── IgnorePartitions: False
           │   ├── InsertFunction: cli.mt_insert_day
           │   ├── Metadata: Marten.Schema.DocumentMetadataCollection
           │   ├── OverwriteFunction: cli.mt_overwrite_day
           │   ├── Partitioning: None
           │   ├── PrimaryKeyTenancyOrdering: TenantId_Then_Id
           │   ├── PropertySearching: JSON_Locator_Only
           │   ├── StructuralTyped: False
           │   ├── SubClasses: Marten.Schema.SubClasses
           │   ├── TableName: cli.mt_doc_day
           │   ├── TenancyStyle: Single
           │   ├── UpdateFunction: cli.mt_update_day
           │   ├── UpsertFunction: cli.mt_upsert_day
           │   ├── UseNumericRevisions: True
           │   ├── UseOptimisticConcurrency: False
           │   └── UseVersionFromMatchingStream: False

         */

        return options;
    }
}

internal class LambdaDocumentPolicy: IDocumentPolicy
{
    private readonly Action<DocumentMapping> _modify;

    public LambdaDocumentPolicy(Action<DocumentMapping> modify)
    {
        _modify = modify;
    }

    public void Apply(DocumentMapping mapping)
    {
        _modify(mapping);
    }
}

public interface IReadOnlyAdvancedOptions
{
    /// <summary>
    ///     Sets Enum values stored as either integers or strings for DuplicatedField.
    /// </summary>
    EnumStorage DuplicatedFieldEnumStorage { get; }

    /// <summary>
    ///     Global default parameters for Hilo sequences within the DocumentStore. Can be overridden per document
    ///     type as well
    /// </summary>
    IReadOnlyHiloSettings HiloSequenceDefaults { get; }

    /// <summary>
    ///     Option to enable or disable usage of default tenant when using multi-tenanted documents
    /// </summary>
    bool DefaultTenantUsageEnabled { get; }

    /// <summary>
    ///     Option to use NGram search using unaccent
    /// </summary>
    public bool UseNGramSearchWithUnaccent { get; }

}

public sealed class MultiHostSettings
{
    /// <summary>
    /// Sets the target session attributes for read-only sessions. Defaults to <see cref="TargetSessionAttributes.ReadWrite"/>
    /// </summary>
    public TargetSessionAttributes ReadSessionPreference { get; set; } = TargetSessionAttributes.ReadWrite;

    /// <summary>
    /// Sets the target session attributes for write sessions. Defaults to <see cref="TargetSessionAttributes.ReadWrite"/>
    /// </summary>
    public TargetSessionAttributes WriteSessionPreference { get; set; } = TargetSessionAttributes.ReadWrite;
}

public class AdvancedOptions: IReadOnlyAdvancedOptions
{
    private readonly StoreOptions _storeOptions;
    private EnumStorage? _duplicatedFieldEnumStorage;

    internal AdvancedOptions(StoreOptions storeOptions)
    {
        _storeOptions = storeOptions;

        // Making the DDL generation be transactional can cause runtime errors.
        // Make the user opt into this
        Migrator.IsTransactional = false;
    }

    /// <summary>
    ///     #5682: the application's own exception transforms, consulted for every database failure this store
    ///     reports BEFORE Marten's built-in ones, so an application can turn a <see cref="Npgsql.PostgresException" />
    ///     with its own SQLSTATE into a typed exception rather than receiving a <see cref="Exceptions.MartenCommandException" />
    ///     and walking <see cref="Exception.InnerException" /> for it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A transform that does not match falls through to Marten's: <c>40001</c> to
    ///         <see cref="Exceptions.ConcurrentUpdateException" />, everything else from Npgsql to
    ///         <see cref="Exceptions.MartenCommandException" />. Because yours run first, one that matches an error
    ///         Marten also translates replaces Marten's translation for this store.
    ///     </para>
    ///     <para>
    ///         Per store, never process-wide: two stores in one process keep their own transforms.
    ///     </para>
    /// </remarks>
    /// <example>
    ///     <code>
    ///     opts.Advanced.ExceptionTransforms.IfExceptionIs&lt;PostgresException&gt;()
    ///         .If(e =&gt; e.SqlState == "CT001")
    ///         .ThenTransformTo(e =&gt; new MyDomainException(e));
    ///     </code>
    /// </example>
    public ExceptionTransforms ExceptionTransforms { get; } = new();

    /// <summary>
    /// Register configurations to the ISerializer that will be applied at the last
    /// second to the application's serializer settings. This was meant for Marten
    /// add ons
    /// </summary>
    /// <param name="configure"></param>
    public void ModifySerializer(Action<ISerializer> configure)
    {
        // Apply it immediately...
        configure(_storeOptions.Serializer());

        _storeOptions.SerializationConfigurations.Add(configure);
    }


    /// <summary>
    ///     Global default parameters for Hilo sequences within the DocumentStore. Can be overridden per document
    ///     type as well
    /// </summary>
    [ChildDescription]
    public HiloSettings HiloSequenceDefaults { get; } = new();


    /// <summary>
    ///     Allows you to modify how the DDL for document tables and upsert functions is
    ///     written
    /// </summary>
    [IgnoreDescription]
    public PostgresqlMigrator Migrator { get; } = new MartenMigrator();

    /// <summary>
    /// Configuration options when using a <see cref="NpgsqlMultiHostDataSource"/>
    /// </summary>
    [ChildDescription]
    public MultiHostSettings MultiHostSettings { get; } = new();

    /// <summary>
    ///     Decides if `timestamp without time zone` database type should be used for `DateTime` DuplicatedField.
    /// </summary>
    public bool DuplicatedFieldUseTimestampWithoutTimeZoneForDateTime { get; set; } = true;

    /// <summary>
    ///     Sets Enum values stored as either integers or strings for DuplicatedField.
    /// </summary>
    public EnumStorage DuplicatedFieldEnumStorage
    {
        get => _duplicatedFieldEnumStorage ?? _storeOptions.EnumStorage;
        set => _duplicatedFieldEnumStorage = value;
    }

    IReadOnlyHiloSettings IReadOnlyAdvancedOptions.HiloSequenceDefaults => HiloSequenceDefaults;


    /// <summary>
    ///     Option to enable or disable usage of default tenant when using multi-tenanted documents
    /// </summary>
    public bool DefaultTenantUsageEnabled { get; set; } = true;

    /// <summary>
    /// Option to use NGram search using unaccent
    /// </summary>
    public bool UseNGramSearchWithUnaccent { get; set; }

    /// <summary>
    ///     marten#6537: when true, <c>Patch().Set(x => x.Member, value)</c> writes the value with the JSON converter
    ///     declared on that member (System.Text.Json's or Newtonsoft's <c>[JsonConverter]</c>), so it stores the same
    ///     JSON as storing the whole document. Off by default: <c>Set()</c> then writes the value as the serializer
    ///     writes any value, as it always has. Code that converts the value itself before <c>Set()</c> has to stop
    ///     doing so when this is on, or the value is converted twice. <c>Set()</c> by member name and the other patch
    ///     operations are not affected.
    /// </summary>
    public bool PatchSetUsesMemberConverters { get; set; }

    /// <summary>
    ///     marten#6564: when true (the default), a <c>SaveChangesAsync()</c> in which PostgreSQL makes every decision
    ///     sends its <c>COMMIT</c> as the last statement of its batch, which saves a network round trip per save.
    ///     That covers quick appends, DCB boundary saves, inline aggregate projections, and <c>Store()</c> and
    ///     <c>Delete()</c> without optimistic concurrency. Set to false to send every <c>COMMIT</c> in a round trip of
    ///     its own, as Marten did before 10.8. False also turns off <see cref="DecideConcurrencyChecksOnServer" />.
    /// </summary>
    public bool CommitInWriteBatch { get; set; } = true;

    /// <summary>
    ///     marten#6564: when true, the checks Marten makes in C# after reading a save's answers are raised by
    ///     PostgreSQL instead, so those saves can send their <c>COMMIT</c> in the same batch too (see
    ///     <see cref="CommitInWriteBatch" />). That covers <c>Insert()</c>, <c>Update()</c>, optimistic concurrency
    ///     and numeric revisions, Rich-mode appends to an existing stream, and saves of more than one batch page.
    ///     The exceptions are the same types as before, with one difference: PostgreSQL stops at the first refusal,
    ///     so a save that loses several checks throws that first exception alone, not an <c>AggregateException</c>
    ///     of all of them. Off by default. Needs no schema change. Saves with a
    ///     transaction participant or a transaction of their own, and the async daemon's batches, keep the
    ///     separate <c>COMMIT</c>.
    /// </summary>
    public bool DecideConcurrencyChecksOnServer { get; set; }


}
