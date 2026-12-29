#nullable enable
using System.Collections.Generic;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Marten.Events.Aggregation;
using Marten.Events.Daemon;
using Marten.Events.Projections;
using Marten.Storage;

namespace Marten.Events;

public interface IReadOnlyEventStoreOptions
{
    /// <summary>
    ///     Advanced configuration for the asynchronous projection execution
    /// </summary>
    IReadOnlyDaemonSettings Daemon { get; }

    /// <summary>
    ///     Configure whether event streams are identified with Guid or strings
    /// </summary>
    public StreamIdentity StreamIdentity { get; }

    /// <summary>
    ///     Configure the event sourcing storage for multi-tenancy
    /// </summary>
    TenancyStyle TenancyStyle { get; }

    /// <summary>
    ///     Override the database schema name for event related tables. By default this
    ///     is the same schema as the document storage
    /// </summary>
    string DatabaseSchemaName { get; }

    /// <summary>
    ///     Metadata configuration
    /// </summary>
    IReadonlyMetadataConfig MetadataConfig { get; }

    /// <summary>
    /// Opt into having Marten process "side effects" on aggregation projections (SingleStreamProjection/MultiStreamProjection) while
    /// running in an Inline lifecycle. Default is true since 10.0
    /// </summary>
    bool EnableSideEffectsOnInlineProjections { get; }

    /// <summary>
    /// Opt into having Marten create a unique index on Event.Id. The default is false. This may
    /// be helpful if you need to create an external reference id to another system, or need to
    /// load events by their Id
    /// </summary>
    bool EnableUniqueIndexOnEventId { get; }

    public EventAppendMode AppendMode { get; }

    /// <summary>
    ///     Configuration for all event store projections
    /// </summary>
    IReadOnlyList<ISubscriptionSource> Projections();

    IReadOnlyList<IEventType> AllKnownEventTypes();

    /// <summary>
    /// Partition the event tables by <c>is_archived</c> with PostgreSQL list partitioning, so archived streams
    /// and their events stay out of the active partition. Defaults to false
    /// </summary>
    bool UseArchivedStreamPartitioning { get; }

    /// <summary>
    /// Opt into a global, partition-spanning unique constraint on stream
    /// identity. Marten writes each new stream's id (or key) into a
    /// non-partitioned <c>mt_streams_identity</c> tracking table at append
    /// time and a unique violation there is translated into
    /// <see cref="ExistingStreamIdCollisionException"/>. This catches reuse of
    /// an identity even after the original stream was archived under
    /// <see cref="UseArchivedStreamPartitioning"/>. Unless set explicitly, it follows
    /// <see cref="UseArchivedStreamPartitioning"/>: on when partitioning is on, off otherwise.
    /// </summary>
    bool EnableStrictStreamIdentityEnforcement { get; }

    /// <summary>
    /// Per-tenant partitioning master flag (CritterStack #209 / Marten #4596).
    /// See <see cref="IEventStoreOptions.UseTenantPartitionedEvents"/>
    /// on the writable interface for the full contract.
    /// </summary>
    bool UseTenantPartitionedEvents { get; }

    /// <summary>
    /// Optional extension point to receive published messages as a side effect from
    /// aggregation projections
    /// </summary>
    IMessageOutbox MessageOutbox { get; }

    /// <summary>
    /// Obsolete and a no-op (#6211). It has done nothing since Marten 8.0, see
    /// <see cref="IEventStoreOptions.UseOptimizedProjectionRebuilds"/>.
    /// </summary>
    [System.Obsolete("UseOptimizedProjectionRebuilds has done nothing since Marten 8.0 removed the stream-by-stream rebuild, and setting it changes nothing. To rebuild a projection one identity at a time, set RebuildStrategy.ByIdentity on the projection's Options.RebuildStrategy or on StoreOptions.Projections.DefaultRebuildStrategy.")]
    bool UseOptimizedProjectionRebuilds { get; }

    /// <summary>
    /// Does Marten require a stream type for any new event streams? This will also
    /// validate that an event stream already exists as part of appending events. Default in 7.0 is false,
    /// but this will be true in 8.0
    /// </summary>
    bool UseMandatoryStreamTypeDeclaration { get; }

    /// <summary>
    /// Enables a background monitor to detect if the advisory lock is lost due to database restart or fail-over. Prevents situations where concurrent running of async daemons may occur on system recovery.
    /// Only relevant when using the async daemon in HotCold mode. Enabled by default.
    /// </summary>
    /// <remarks>
    /// This will show up as a SELECT SLEEP query with a 60-second sleep interval. This does not add any additional load to your database, regardless of what your monitoring tools might say.
    /// </remarks>
    public bool UseMonitoredAdvisoryLock { get; }

    /// <summary>
    /// Uses a transaction-scoped advisory lock for HotCold leadership instead of a session-scoped one. This improves compatibility with PgBouncer in transaction pooling mode, but keeps a transaction open on the leader's connection for as long as it holds leadership. Disabled by default.
    /// </summary>
    public bool UseAdvisoryLockTransaction { get; }

    /// <summary>
    /// Opt into different aliasing styles for .NET event types
    /// </summary>
    EventNamingStyle EventNamingStyle { get; }

    /// <summary>
    /// Opt into more robust tracking of asynchronous projection behavior. Default is true since Marten 9.0.
    /// This adds extra tables, functions, and columns to your Marten event store schema
    /// </summary>
    public bool EnableAdvancedAsyncTracking { get; }

    /// <summary>
    /// Leave events marked as "skipped" in the database out of projections and subscriptions. Use this to
    /// "cure" bad events. Default is true since 10.0
    /// </summary>
    bool EnableEventSkippingInProjectionsOrSubscriptions { get; }

    /// <summary>
    /// Index names that the schema migration functionality should ignore on the event-store tables.
    /// </summary>
    IReadOnlyList<string> IgnoredIndexes { get; }

    /// <summary>
    /// When enabled, adds heartbeat, agent_status, pause_reason, running_on_node, and
    /// warning/critical-behind-threshold columns to the event progression table for
    /// CritterWatch monitoring.
    /// <para>
    /// This is the long-standing Marten-side toggle; #4686 added the storage-agnostic
    /// <see cref="IEventStoreInstrumentation.ExtendedProgressionEnabled"/> as a sibling so
    /// store-agnostic monitoring tooling (e.g. <c>Wolverine.CritterWatch.Marten</c>) can flip
    /// the switch via the JasperFx.Events abstraction without referencing Marten's concrete
    /// option type. Both names refer to the same underlying field (on by default since 10.0, #5763); new code is encouraged to
    /// prefer <c>ExtendedProgressionEnabled</c> on the interface.
    /// </para>
    /// </summary>
    bool EnableExtendedProgressionTracking { get; }
}
