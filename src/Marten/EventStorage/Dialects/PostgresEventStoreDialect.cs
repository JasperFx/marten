#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using JasperFx.Core;
using JasperFx.Events;
using Marten.EventStorage.Quick;
using Marten.EventStorage.QuickWithServerTimestamps;
using Marten.Internal.Storage;
using Marten.Events;
using Marten.Events.Archiving;
using Marten.Events.CodeGeneration;
using Marten.Events.Schema;
using Marten.Exceptions;
using Marten.Events.Operations;
using Marten.Services;
using Marten.Storage;
using Marten.Storage.Metadata;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;
using Weasel.Storage;

namespace Marten.EventStorage.Dialects;

/// <summary>
/// Postgres implementation of <see cref="IEventStoreSqlDialect"/>. Produces
/// the same SQL the codegen path emits today — composed once at startup
/// rather than emitted into method bodies.
/// </summary>
/// <remarks>
/// <para>
/// Column ordering matches
/// <see cref="EventDocumentStorageGenerator.buildAppendEventOperation"/>:
/// <see cref="EventsTable.SelectColumns"/> sequence, minus the
/// <see cref="IsArchivedColumn"/> (select-only), with the
/// <see cref="SequenceColumn"/> moved to the end so its server-side
/// <c>nextval()</c> runs after the explicit binds. The Rich-mode metadata
/// binder list aligns to that ordering — the dialect builds both in
/// lockstep so the SQL and the parameter binds stay in sync.
/// </para>
/// </remarks>
internal sealed class PostgresEventStoreDialect: IEventStoreSqlDialect
{
    // marten#6549: for the per-event insert of the events that an asynchronous projection raises. See BuildRaisedEventSql.
    private readonly bool _forRaisedEvents;

    public PostgresEventStoreDialect(bool forRaisedEvents = false) => _forRaisedEvents = forRaisedEvents;

    public RichEventStorageDescriptor BuildRichDescriptor(EventRegistry registry, IStorageSerializer storageSerializer)
    {
        // The neutral IEventStoreSqlDialect contract (Weasel.Storage) types these as
        // EventRegistry / IStorageSerializer; Marten's concrete types derive from both.
        var graph = (EventGraph)registry;
        var serializer = (ISerializer)storageSerializer;
        var (orderedColumns, sqlPrefix) = BuildAppendEventFullColumnsAndPrefix(graph);
        var storageDialect = ResolveStorageDialect(graph);
        var metadataBinders = SelectRichMetadataBinders(orderedColumns, storageDialect);
        // #4428: side-effect replay through EventSlice.BuildOperations calls
        // QuickAppendEventWithVersion on the Rich storage. That path uses the
        // same per-event INSERT shape but with a server-side seq_id nextval()
        // literal and no SequenceColumnBinder.
        var metadataBindersWithoutSequence = SelectQuickModeMetadataBinders(orderedColumns, storageDialect);
        var quickWithVersionSuffix = BuildAppendEventQuickWithVersionSuffix(graph);
        var isConjoined = graph.TenancyStyle == TenancyStyle.Conjoined;
        var isGuid = graph.StreamIdentity == StreamIdentity.AsGuid;

        return new RichEventStorageDescriptor(
            appendEventSqlPrefix: sqlPrefix,
            appendEventSqlSuffix: ")",
            insertStreamSql: BuildInsertStreamSql(graph),
            updateStreamVersionSql: BuildUpdateStreamVersionSql(graph),
            // #4515 dispatch: binary events write a {} placeholder to `data`
            // (the canonical "valid but empty" jsonb) and the real payload to
            // `bdata`. JSON events write JSON to `data` and NULL to `bdata`.
            // The split lets a single mt_events table hold both serialization
            // formats without a schema flip.
            serializeEventData: e =>
            {
                var mapping = graph.EventMappingFor(e.EventType);
                return mapping?.IsBinary == true
                    ? "{}"
                    : serializer.ToJson(e.Data);
            },
            serializeEventBdata: e => SerializeBdataToArray(graph, e),
            metadataBinders: metadataBinders)
        {
            IsTenancyConjoined = isConjoined,
            AssertStreamVersionSql = BuildAssertStreamVersionSql(graph),
            IsGuidStreamIdentity = isGuid,
            Dialect = storageDialect,
            AppendEventQuickWithVersionSqlSuffix = quickWithVersionSuffix,
            MetadataBindersWithoutSequence = metadataBindersWithoutSequence,
            ConfigureInsertStreamCommand = Adapt(BuildInsertStreamCommandConfigurer(graph, isConjoined, isGuid)),
            TransformInsertStreamException = MapInsertStreamException,
            // #5473 / weasel#596. Rich only — see MapAppendEventException.
            TransformAppendEventException = MapAppendEventException,
            ConfigureUpdateStreamVersionCommand = Adapt(BuildUpdateStreamVersionCommandConfigurer(graph, isConjoined, isGuid)),
        };
    }

    /// <summary>
    /// The <c>bdata</c> payload of a binary event as an exact-length <c>byte[]</c>, or <c>null</c> for a JSON
    /// event. This fills Weasel.Storage's <c>SerializeEventBdata</c> descriptor slot, typed
    /// <c>Func&lt;IEvent, byte[]?&gt;</c>, which the Weasel-owned per-event operations bind as the parameter
    /// value itself: the Rich append, and the Quick per-event insert used for side-effect replay and
    /// tombstones.
    /// </summary>
    /// <remarks>
    /// #5731 deliberately leaves this on <c>Serialize(Type, object)</c> rather than the pooled
    /// <c>Serialize(Type, object, IBufferWriter&lt;byte&gt;)</c>: a slot that has to hand over a sized array
    /// costs at least one array per event either way, and that is exactly what <c>Serialize(Type, object)</c>
    /// returns, while staging it in a pooled buffer first would add a second copy for every serializer that
    /// relies on the interface's default buffer-writer member. Pooling these needs the slot itself to change
    /// in Weasel.Storage. The batched Quick append, the default append path, does not come through here: its
    /// operation resolves the serializer with <see cref="BinarySerializerLookup" /> and writes into a pooled
    /// buffer.
    /// </remarks>
    private static byte[]? SerializeBdataToArray(EventGraph graph, IEvent e)
    {
        var mapping = graph.EventMappingFor(e.EventType);
        return mapping?.IsBinary == true
            ? mapping.BinarySerializer!.Serialize(e.EventType, e.Data)
            : null;
    }

    /// <summary>
    /// #5731: the binary serializer for an event, or <c>null</c> when it is stored as JSON, for the batched
    /// Quick append operations that write <c>bdata</c> into a pooled buffer.
    /// </summary>
    private static Func<IEvent, JasperFx.Events.IEventBinarySerializer?> BinarySerializerLookup(EventGraph graph)
        => e => graph.EventMappingFor(e.EventType) is { IsBinary: true } mapping ? mapping.BinarySerializer : null;

    /// <summary>
    /// Builds the per-call closure that issues the <c>insert into mt_streams</c>
    /// command. Mirrors <c>EventDocumentStorageGenerator.buildInsertStream</c>
    /// for the non-strict-identity case (the strict-identity CTE variant
    /// rejects early at descriptor-build time — see <see cref="BuildRichDescriptor"/>).
    /// </summary>
    /// <remarks>
    /// Column order on the codegen path comes from
    /// <c>StreamsTable.Columns.OfType&lt;IStreamTableColumn&gt;().Where(x => x.Writes)</c>.
    /// For the vanilla configuration that's:
    /// <list type="bullet">
    ///   <item>Conjoined: <c>tenant_id, id, type, version</c></item>
    ///   <item>Single tenant: <c>id, type, version, tenant_id</c></item>
    /// </list>
    /// (<c>timestamp</c> and <c>created</c> are <c>Writes=false</c>;
    /// <c>is_archived</c> isn't an <c>IStreamTableColumn</c>.)
    /// </remarks>
    /// <summary>
    /// Adapts a Postgres-typed stream-command configurer to the neutral
    /// <c>Action&lt;Weasel.Core.ICommandBuilder, StreamAction&gt;</c> slot the moved
    /// descriptors (Weasel.Storage) now expose. The runtime command builder is
    /// always the Postgres one, so the cast back inside the adapter is safe —
    /// this is the same dialect-boundary downcast the operations do.
    /// </summary>
    private static Action<Weasel.Core.ICommandBuilder, StreamAction> Adapt(
        Action<ICommandBuilder, StreamAction> pgConfigurer)
        => (builder, stream) => pgConfigurer((ICommandBuilder)builder, stream);

    /// <summary>
    /// #4821 event E3: the InsertStream ops moved onto the neutral
    /// <c>Weasel.Storage.InsertStreamOperationBase</c>, which can't carry the
    /// Postgres-specific exception translation. Supply it as the descriptor's
    /// <c>TransformInsertStreamException</c> closure — this is now the sole
    /// implementation of that translation (the old
    /// <c>Marten.Events.Operations.InsertStreamBase.TryTransform</c> it was
    /// lifted from is orphaned and <c>[Obsolete]</c>, see #5339): a
    /// unique-violation on <c>mt_streams</c> / <c>mt_streams_identity</c>
    /// becomes an <see cref="ExistingStreamIdCollisionException"/> (also
    /// unwrapping a <see cref="MartenCommandException"/>). Returns null when the
    /// exception isn't a stream-id collision, leaving it untranslated.
    /// </summary>
    private static Exception? MapInsertStreamException(Exception original, StreamAction stream)
    {
        if (original is MartenCommandException mce && mce.InnerException is { } inner && MatchesStreamCollision(inner))
            return new ExistingStreamIdCollisionException((object?)stream.Key ?? stream.Id, stream.AggregateType);

        if (MatchesStreamCollision(original))
            return new ExistingStreamIdCollisionException((object?)stream.Key ?? stream.Id, stream.AggregateType);

        return null;
    }

    /// <summary>
    ///     #5473 / weasel#596. The rich append path detects a lost optimistic-concurrency race in the
    ///     database: the event row insert violates the <c>(stream_id, version)</c> unique key on
    ///     <c>mt_events</c>. Before this closure existed, the only translation was the store-GLOBAL
    ///     <c>EventStreamUnexpectedMaxEventIdExceptionTransform</c>, which sees the
    ///     <see cref="PostgresException" /> and nothing else — so it recovered the stream id by regex
    ///     over <c>Detail</c>, which Npgsql redacts unless the connection string carries
    ///     <c>Include Error Detail=true</c> (which a production connection string generally should
    ///     not), and it could never populate <c>AggregateType</c> at all because it never had the
    ///     <see cref="StreamAction" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The operation knows all of it. <c>Id</c>/<c>Key</c>, <c>AggregateType</c> and
    ///         <c>ExpectedVersionOnServer</c> come off the stream, so they are correct regardless of
    ///         redaction. Only <c>actual</c> still depends on the detail: recovering the stream's real
    ///         current version after the fact would need a second connection, because the transaction
    ///         is already aborted when the 23505 is raised. Polecat and Fisher avoid that by reading
    ///         the version in-session before appending, which is the design to copy if Marten ever
    ///         wants <c>actual</c> here — not a post-hoc query.
    ///     </para>
    ///     <para>
    ///         Installed on the RICH descriptor only. The quick paths raise MT003 from
    ///         <c>mt_quick_append_events</c> and <c>QuickAppendEventsOperationBase.TryTransform</c>
    ///         already builds the exception from the <c>StreamAction</c> there.
    ///     </para>
    /// </remarks>
    private static Exception? MapAppendEventException(Exception original, StreamAction stream)
    {
        // Unwrap the same way MapInsertStreamException does — the batch may have wrapped it.
        var pg = original as PostgresException
                 ?? (original as MartenCommandException)?.InnerException as PostgresException;

        if (pg is null || !EventVersionConstraint.IsVersionCollision(pg))
        {
            return null;
        }

        var (_, actual) = EventVersionConstraint.ReadDetail(pg);

        return new EventStreamUnexpectedMaxEventIdException(
            (object?)stream.Key ?? stream.Id,
            stream.AggregateType,
            stream.ExpectedVersionOnServer ?? -1,
            actual);
    }

    private static bool MatchesStreamCollision(Exception e)
        => e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
           && StreamsTable.IsStreamCollisionTable(pg.TableName);

    private static Action<ICommandBuilder, StreamAction> BuildInsertStreamCommandConfigurer(
        EventGraph graph, bool isConjoined, bool isGuid)
    {
        // #4427: strict-identity enforcement wraps the mt_streams insert in
        // a modifying CTE that chains an insert into the non-partitioned
        // mt_streams_identity tracking table. Without the CTE the codegen
        // path's collision detection across archive-partition boundaries
        // doesn't fire under UseArchivedStreamPartitioning, because the
        // active partition's unique index doesn't span partitions. The
        // resulting unique-violation surfaces with
        // TableName = mt_streams_identity, which MatchesStreamCollision above
        // already translates into ExistingStreamIdCollisionException —
        // hence "implement the CTE; do not invent a new exception path."
        var (sqlPrefix, sqlSuffix) = graph.EnableStrictStreamIdentityEnforcement
            ? BuildStrictIdentityInsertStreamSql(graph, isConjoined)
            : (BuildInsertStreamSqlPrefix(graph, isConjoined), ")");

        if (isConjoined)
        {
            if (isGuid)
            {
                return (builder, stream) =>
                {
                    builder.Append(sqlPrefix);
                    var pb = builder.CreateGroupedParameterBuilder(',');
                    pb.AppendParameter(stream.TenantId, NpgsqlDbType.Varchar);
                    pb.AppendParameter(stream.Id, NpgsqlDbType.Uuid);
                    pb.AppendParameter(stream.AggregateTypeName, NpgsqlDbType.Varchar);
                    pb.AppendParameter(stream.Version, NpgsqlDbType.Bigint);
                    builder.Append(sqlSuffix);
                };
            }

            return (builder, stream) =>
            {
                builder.Append(sqlPrefix);
                var pb = builder.CreateGroupedParameterBuilder(',');
                pb.AppendParameter(stream.TenantId, NpgsqlDbType.Varchar);
                pb.AppendParameter(stream.Key, NpgsqlDbType.Varchar);
                pb.AppendParameter(stream.AggregateTypeName, NpgsqlDbType.Varchar);
                pb.AppendParameter(stream.Version, NpgsqlDbType.Bigint);
                builder.Append(sqlSuffix);
            };
        }

        if (isGuid)
        {
            return (builder, stream) =>
            {
                builder.Append(sqlPrefix);
                var pb = builder.CreateGroupedParameterBuilder(',');
                pb.AppendParameter(stream.Id, NpgsqlDbType.Uuid);
                pb.AppendParameter(stream.AggregateTypeName, NpgsqlDbType.Varchar);
                pb.AppendParameter(stream.Version, NpgsqlDbType.Bigint);
                pb.AppendParameter(stream.TenantId, NpgsqlDbType.Varchar);
                builder.Append(sqlSuffix);
            };
        }

        return (builder, stream) =>
        {
            builder.Append(sqlPrefix);
            var pb = builder.CreateGroupedParameterBuilder(',');
            pb.AppendParameter(stream.Key, NpgsqlDbType.Varchar);
            pb.AppendParameter(stream.AggregateTypeName, NpgsqlDbType.Varchar);
            pb.AppendParameter(stream.Version, NpgsqlDbType.Bigint);
            pb.AppendParameter(stream.TenantId, NpgsqlDbType.Varchar);
            builder.Append(sqlSuffix);
        };
    }

    /// <summary>
    /// SQL prefix for <c>insert into {schema}.mt_streams (cols...) values (</c>
    /// — column list matches the bind order produced by
    /// <see cref="BuildInsertStreamCommandConfigurer"/>.
    /// </summary>
    private static string BuildInsertStreamSqlPrefix(EventGraph graph, bool isConjoined)
    {
        // Mirror StreamsTable column ordering — TenantIdColumn is PK-first
        // for conjoined; otherwise it lands after the always-on columns.
        var cols = isConjoined
            ? "tenant_id, id, type, version"
            : "id, type, version, tenant_id";

        return $"insert into {graph.DatabaseSchemaName}.{StreamsTable.TableName} ({cols}) values (";
    }

    /// <summary>
    /// SQL prefix + suffix pair for the strict-identity-enforcement variant
    /// of the <c>mt_streams</c> insert (#4427). Wraps the vanilla insert in
    /// a modifying CTE that chains an insert into
    /// <see cref="StreamIdentityEnforcementTable"/>:
    /// <code>
    /// with new_stream as (insert into mt_streams (...) values (...) returning &lt;identity_cols&gt;)
    /// insert into mt_streams_identity (&lt;identity_cols&gt;) select &lt;identity_cols&gt; from new_stream
    /// </code>
    /// The chained insert raises <c>UniqueViolation</c> with
    /// <c>TableName = mt_streams_identity</c> on collision, which
    /// <c>MatchesStreamCollision</c> already maps to
    /// <c>ExistingStreamIdCollisionException</c>. No new parameters — the
    /// CTE pipes the just-inserted identity through.
    /// </summary>
    /// <remarks>
    /// Mirrors <c>EventDocumentStorageGenerator.buildInsertStream</c>'s
    /// strict-identity branch — column order is exactly what
    /// <see cref="BuildInsertStreamSqlPrefix"/> produces, so the
    /// per-variant parameter-bind code is unchanged.
    /// </remarks>
    private static (string Prefix, string Suffix) BuildStrictIdentityInsertStreamSql(
        EventGraph graph, bool isConjoined)
    {
        var identityCols = isConjoined ? "tenant_id, id" : "id";
        var streamsCols = isConjoined
            ? "tenant_id, id, type, version"
            : "id, type, version, tenant_id";

        var prefix = $"with new_stream as (insert into {graph.DatabaseSchemaName}.{StreamsTable.TableName} " +
                     $"({streamsCols}) values (";

        var suffix = $") returning {identityCols}) " +
                     $"insert into {graph.DatabaseSchemaName}.{StreamIdentityEnforcementTable.TableName} ({identityCols}) " +
                     $"select {identityCols} from new_stream";

        return (prefix, suffix);
    }

    /// <summary>
    /// Closure for <c>update mt_streams set version = $1 where id = $2 and version = $3 [and tenant_id = $4] returning version</c>.
    /// </summary>
    /// <remarks>
    /// Mirrors <c>EventDocumentStorageGenerator.buildUpdateStreamVersion</c>.
    /// The base <see cref="UpdateStreamVersion"/>.Postprocess raises
    /// <c>EventStreamUnexpectedMaxEventIdException</c> when zero rows are
    /// affected (the expected-version guard fired).
    /// </remarks>
    private static Action<ICommandBuilder, StreamAction> BuildUpdateStreamVersionCommandConfigurer(
        EventGraph graph, bool isConjoined, bool isGuid)
    {
        var setVersionPrefix = $"update {graph.DatabaseSchemaName}.{StreamsTable.TableName} set version = ";

        return (builder, stream) =>
        {
            builder.Append(setVersionPrefix);
            // Single GroupedParameterBuilder with no separator — we
            // interleave AppendSql between each parameter manually.
            var pb = builder.CreateGroupedParameterBuilder();
            pb.AppendParameter(stream.Version, NpgsqlDbType.Bigint);

            builder.Append(" where id = ");
            if (isGuid)
                pb.AppendParameter(stream.Id, NpgsqlDbType.Uuid);
            else
                pb.AppendParameter(stream.Key, NpgsqlDbType.Varchar);

            builder.Append(" and version = ");
            pb.AppendParameter(stream.ExpectedVersionOnServer!.Value, NpgsqlDbType.Bigint);

            if (isConjoined)
            {
                builder.Append(" and tenant_id = ");
                pb.AppendParameter(stream.TenantId, NpgsqlDbType.Varchar);
            }

            builder.Append(" returning version");
        };
    }

    public QuickEventStorageDescriptor BuildQuickDescriptor(EventRegistry registry, IStorageSerializer storageSerializer)
    {
        var graph = (EventGraph)registry;
        var serializer = (ISerializer)storageSerializer;
        // #4515 Phase 2: Quick mode now supports binary events too. The
        // mt_quick_append_events PG function gained a `bdatas bytea[]`
        // parameter that's inserted into mt_events.bdata in parallel with
        // bodies[]. SerializeEventBdata below dispatches per event type
        // (real bytes for binary events, null for JSON).

        var (isConjoined, isGuid, hasCausation, hasCorrelation, hasHeaders, hasUserName, hasTagWrites)
            = ReadQuickFlags(graph);

        var (orderedColumns, appendEventSqlPrefix) = BuildAppendEventFullColumnsAndPrefix(graph);
        var storageDialect = ResolveStorageDialect(graph);
        var quickWithVersionSuffix = BuildAppendEventQuickWithVersionReturningSequenceSuffix(graph);
        if (_forRaisedEvents)
        {
            (appendEventSqlPrefix, quickWithVersionSuffix) = BuildRaisedEventSql(graph, orderedColumns);
        }

        var quickMetadataBinders = SelectQuickModeMetadataBinders(orderedColumns, storageDialect);
        var fullMetadataBinders = SelectRichMetadataBinders(orderedColumns, storageDialect);
        var binarySerializerFor = BinarySerializerLookup(graph);

        return new QuickEventStorageDescriptor(
            quickAppendEventsSql: BuildQuickAppendEventsSql(graph, serverTimestamps: false),
            insertStreamSql: BuildInsertStreamSql(graph),
            updateStreamVersionSql: BuildUpdateStreamVersionSql(graph),
            // #4515 Phase 2: binary events write {} to data + real bytes to
            // bdata; JSON events write JSON to data + NULL to bdata. Same
            // dispatch shape as the Rich descriptor.
            serializeEventData: e =>
            {
                var mapping = graph.EventMappingFor(e.EventType);
                return mapping?.IsBinary == true
                    ? "{}"
                    : serializer.ToJson(e.Data);
            },
            serializeEventBdata: e => SerializeBdataToArray(graph, e))
        {
            IsGuidStreamIdentity = isGuid,
            Dialect = storageDialect,
            IsTenancyConjoined = isConjoined,
            AssertStreamVersionSql = BuildAssertStreamVersionSql(graph),
            HasCausationId = hasCausation,
            HasCorrelationId = hasCorrelation,
            HasHeaders = hasHeaders,
            HasUserName = hasUserName,
            HasTagWrites = hasTagWrites,
            // #4614: pass-through the partitioning + bigint flags so the operation
            // knows whether to bind the trailing optimistic-concurrency parameter
            // and what NpgsqlDbType it should be.
            UseTenantPartitionedEvents = graph.UseTenantPartitionedEvents,
            UseBigIntEvents = graph.EnableBigIntEvents,
            ConfigureInsertStreamCommand = Adapt(BuildInsertStreamCommandConfigurer(graph, isConjoined, isGuid)),
            TransformInsertStreamException = MapInsertStreamException,
            ConfigureUpdateStreamVersionCommand = Adapt(BuildUpdateStreamVersionCommandConfigurer(graph, isConjoined, isGuid)),
            AppendEventSqlPrefix = appendEventSqlPrefix,
            AppendEventSqlSuffix = quickWithVersionSuffix,
            AppendEventSqlReturnsSequence = true,
            MetadataBinders = quickMetadataBinders,
            AppendEventFullSqlSuffix = ")",
            AppendEventFullMetadataBinders = fullMetadataBinders,
            // The Postgres batch shape: array parameters bound to the
            // mt_quick_append_events function. Dialect-owned because the batch
            // SQL + parameter shape are inherently provider-specific.
            // #5731: the batched op writes binary payloads into a pooled buffer, so it resolves each
            // event's binary serializer itself instead of calling SerializeEventBdata above.
            CreateQuickAppendEventsOperation = (descriptor, stream) =>
                new QuickAppendEventsOperation(descriptor, stream, binarySerializerFor),
        };
    }

    public QuickWithServerTimestampsEventStorageDescriptor BuildQuickWithServerTimestampsDescriptor(
        EventRegistry registry, IStorageSerializer storageSerializer)
    {
        var graph = (EventGraph)registry;
        var serializer = (ISerializer)storageSerializer;
        // #4515 Phase 2: Quick-with-server-timestamps supports binary events
        // too — see BuildQuickDescriptor for the dispatch shape.

        var (isConjoined, isGuid, hasCausation, hasCorrelation, hasHeaders, hasUserName, hasTagWrites)
            = ReadQuickFlags(graph);

        var (orderedColumns, appendEventSqlPrefix) = BuildAppendEventFullColumnsAndPrefix(graph);
        var storageDialect = ResolveStorageDialect(graph);
        var quickWithVersionSuffix = BuildAppendEventQuickWithVersionReturningSequenceSuffix(graph);
        var quickMetadataBinders = SelectQuickModeMetadataBinders(orderedColumns, storageDialect);
        var fullMetadataBinders = SelectRichMetadataBinders(orderedColumns, storageDialect);
        var binarySerializerFor = BinarySerializerLookup(graph);

        return new QuickWithServerTimestampsEventStorageDescriptor(
            quickAppendEventsWithServerTimestampsSql: BuildQuickAppendEventsSql(graph, serverTimestamps: true),
            insertStreamSql: BuildInsertStreamSql(graph),
            updateStreamVersionSql: BuildUpdateStreamVersionSql(graph),
            // #4515 Phase 2: same dispatch as BuildQuickDescriptor.
            serializeEventData: e =>
            {
                var mapping = graph.EventMappingFor(e.EventType);
                return mapping?.IsBinary == true
                    ? "{}"
                    : serializer.ToJson(e.Data);
            },
            serializeEventBdata: e => SerializeBdataToArray(graph, e))
        {
            IsGuidStreamIdentity = isGuid,
            Dialect = storageDialect,
            IsTenancyConjoined = isConjoined,
            AssertStreamVersionSql = BuildAssertStreamVersionSql(graph),
            HasCausationId = hasCausation,
            HasCorrelationId = hasCorrelation,
            HasHeaders = hasHeaders,
            HasUserName = hasUserName,
            HasTagWrites = hasTagWrites,
            // #4614: pass-through the partitioning + bigint flags so the operation
            // knows whether to bind the trailing optimistic-concurrency parameter
            // and what NpgsqlDbType it should be.
            UseTenantPartitionedEvents = graph.UseTenantPartitionedEvents,
            UseBigIntEvents = graph.EnableBigIntEvents,
            ConfigureInsertStreamCommand = Adapt(BuildInsertStreamCommandConfigurer(graph, isConjoined, isGuid)),
            TransformInsertStreamException = MapInsertStreamException,
            ConfigureUpdateStreamVersionCommand = Adapt(BuildUpdateStreamVersionCommandConfigurer(graph, isConjoined, isGuid)),
            AppendEventSqlPrefix = appendEventSqlPrefix,
            AppendEventSqlSuffix = quickWithVersionSuffix,
            AppendEventSqlReturnsSequence = true,
            MetadataBinders = quickMetadataBinders,
            AppendEventFullSqlSuffix = ")",
            AppendEventFullMetadataBinders = fullMetadataBinders,
            // #5731: see BuildQuickDescriptor.
            CreateQuickAppendEventsOperation = (descriptor, stream) =>
                new QuickAppendEventsWithServerTimestampsOperation(descriptor, stream, binarySerializerFor),
        };
    }

    /// <summary>
    /// SQL suffix for the per-event <c>QuickWithVersion</c> path used by the
    /// Quick appender. Carries the seq_id <c>nextval(...)</c> server-side
    /// literal + closing paren. Mirrors
    /// <c>SequenceColumn.ValueSql(graph, AppendMode.QuickWithVersion)</c>:
    /// <c>nextval('{schema}.mt_events_sequence')</c>.
    /// </summary>
    private static string BuildAppendEventQuickWithVersionSuffix(EventGraph graph)
        => $", nextval('{graph.DatabaseSchemaName}.mt_events_sequence'))";

    /// <summary>
    /// The Quick paths' suffix, returning the <c>seq_id</c> the INSERT drew so the operation can write it onto
    /// <c>IEvent.Sequence</c> (<c>AppendEventSqlReturnsSequence</c>). Without it a <c>StartStream</c> on the
    /// per-event route keeps <c>Sequence</c> 0, and a failure later in the batch leaves numbers no tombstone fills
    /// (#5454). Rich's side-effect replay keeps <see cref="BuildAppendEventQuickWithVersionSuffix"/>.
    /// </summary>
    private static string BuildAppendEventQuickWithVersionReturningSequenceSuffix(EventGraph graph)
        => BuildAppendEventQuickWithVersionSuffix(graph) + " returning seq_id";

    /// <summary>
    /// marten#6549: the same insert with the same parameters, but the version comes from the stream's row, which moves on
    /// in the same statement. The version that JasperFx.Events counted for a raised event is bound and not used.
    /// </summary>
    /// <remarks>
    /// Without a row for the stream the version is null and the insert fails. It must not lose the event silently.
    /// </remarks>
    private static (string Prefix, string Suffix) BuildRaisedEventSql(EventGraph graph,
        IReadOnlyList<IEventTableColumn> columns)
    {
        var schema = graph.DatabaseSchemaName;
        var streams = $"{schema}.{StreamsTable.TableName}";
        var where = "s.id = e.stream_id";
        if (graph.TenancyStyle == TenancyStyle.Conjoined) where += " and s.tenant_id = e.tenant_id";

        // An archived stream and a live one can have the same identity here. The live one is meant if there is one.
        if (graph.UseArchivedStreamPartitioning)
        {
            where += $" and s.is_archived = (select bool_and(a.is_archived) from {streams} a where " +
                     where.Replace("s.", "a.") + ")";
        }

        // marten#6395: under UseTenantPartitionedEvents each tenant has its own sequence, named as in mt_quick_append_events.
        // Without a partition for the tenant the number is null and the insert fails.
        var next = graph.UseTenantPartitionedEvents
            ? $"nextval(format('%I.%I', '{schema}', 'mt_events_sequence_' || (select t.partition_suffix from " +
              $"{graph.Options.TenantPartitions!.TenantsTableName} t where t.partition_value = e.tenant_id))::regclass)"
            : $"nextval('{schema}.mt_events_sequence')";

        // The sequence number is the last column and has no parameter. It is drawn behind the update, which locks the row, so
        // that a stream's versions and sequence numbers have the same order.
        var names = columns.Select(x => x.Name).ToArray();
        var bound = names[..^1];
        var target = names.Join(", ");
        var archived = "";

        // marten#6554: here a foreign key keeps live events out of an archived stream
        if (graph.UseArchivedStreamPartitioning)
        {
            target += $", {IsArchivedColumn.ColumnName}";
            archived = $", stream.{IsArchivedColumn.ColumnName}";
        }

        var suffix = $")), stream as (update {streams} s set version = s.version + 1 from e where {where} " +
                     $"returning s.version, s.{IsArchivedColumn.ColumnName}) insert into {schema}.mt_events ({target}) " +
                     $"select {bound.Select(x => x == "version" ? "stream.version" : "e." + x).Join(", ")}, {next}{archived} " +
                     "from e left join stream on true returning seq_id";

        return ($"with e ({bound.Join(", ")}) as (values (", suffix);
    }

    /// <summary>
    /// Picks the metadata binders for the Quick-paths' per-event
    /// QuickWithVersion INSERT. Same shape as
    /// <see cref="SelectRichMetadataBinders"/> EXCEPT
    /// <c>SequenceColumnBinder</c> is excluded — seq_id comes from the
    /// server-side <c>nextval(...)</c> literal in the SQL suffix, not a
    /// bound parameter.
    /// </summary>
    private static IEventMetadataBinder[] SelectQuickModeMetadataBinders(
        IReadOnlyList<IEventTableColumn> orderedColumns, IStorageDialect dialect)
    {
        var binders = new List<IEventMetadataBinder>(4);
        foreach (var column in orderedColumns)
        {
            if (IsCoreColumn(column)) continue;

            switch (column.Name)
            {
                // seq_id: handled by the SQL suffix (nextval literal); NO binder.
                case "seq_id":
                case "mt_events_sequence":
                    continue;

                case "causation_id":
                    binders.Add(new CausationIdColumnBinder(dialect));
                    break;

                case "correlation_id":
                    binders.Add(new CorrelationIdColumnBinder(dialect));
                    break;

                case "user_name":
                    binders.Add(new UserNameColumnBinder(dialect));
                    break;

                case "headers":
                    binders.Add(new HeadersColumnBinder(dialect));
                    break;

                default:
                    throw new NotSupportedException(
                        $"No closed-shape Quick-mode QuickWithVersion binder for the '{column.Name}' column. " +
                        $"Disable the relevant StoreOptions.Events.Metadata or DcbStorageMode flag, " +
                        $"or wait for the binder to land per #4416.");
            }
        }

        return binders.ToArray();
    }

    /// <summary>
    /// Reads the configuration flags that the Quick paths' operations care about.
    /// Mirrors the conditional code-emit gates in
    /// <c>EventDocumentStorageGenerator.buildQuickAppendOperation</c>:
    /// presence of optional metadata columns, tenancy style, stream identity,
    /// and the DCB tag-write predicate (<c>TagTypes.Count &gt; 0 &amp;&amp;
    /// DcbStorageMode != HStore</c>; HStore mode binds one <c>hstore[]</c> instead, see
    /// <c>QuickAppendEventsOperationBase.writeHstoreTagValues</c>, #5896).
    /// </summary>
    private static (bool IsConjoined, bool IsGuid, bool HasCausation, bool HasCorrelation,
        bool HasHeaders, bool HasUserName, bool HasTagWrites) ReadQuickFlags(EventGraph graph)
    {
        var table = new EventsTable(graph);
        return (
            IsConjoined: graph.TenancyStyle == TenancyStyle.Conjoined,
            IsGuid: graph.StreamIdentity == StreamIdentity.AsGuid,
            HasCausation: table.Columns.OfType<CausationIdColumn>().Any(),
            HasCorrelation: table.Columns.OfType<CorrelationIdColumn>().Any(),
            HasHeaders: table.Columns.OfType<HeadersColumn>().Any(),
            HasUserName: table.Columns.OfType<UserNameColumn>().Any(),
            HasTagWrites: graph.TagTypes.Count > 0 && graph.DcbStorageMode != DcbStorageMode.HStore);
    }

    /// <summary>
    /// Mirrors <c>EventDocumentStorageGenerator.buildAppendEventOperation</c>:
    /// <c>EventsTable.SelectColumns()</c> minus <see cref="IsArchivedColumn"/>,
    /// with <see cref="SequenceColumn"/> pushed to the end. Returns the
    /// ordered column list (used to pick the matching metadata binders)
    /// AND the composed SQL prefix (ending at <c>VALUES (</c>).
    /// </summary>
    private static (IReadOnlyList<IEventTableColumn> Columns, string Sql) BuildAppendEventFullColumnsAndPrefix(EventGraph graph)
    {
        var columns = new EventsTable(graph)
            .SelectColumns()
            .Where(x => x is not IsArchivedColumn)
            .ToList();

        var sequence = columns.OfType<SequenceColumn>().Single();
        columns.Remove(sequence);
        columns.Add(sequence);

        var prefix = $"insert into {graph.DatabaseSchemaName}.mt_events (" +
                     columns.Select(c => c.Name).Join(", ") +
                     ") values (";

        return (columns, prefix);
    }

    /// <summary>
    /// The Postgres <see cref="IStorageDialect"/> the closed-shape event
    /// binders + per-event ops use to set provider parameter types via
    /// <see cref="IStorageDialect.SetParameterType"/> — keeping them free of a
    /// direct Npgsql reference. <see cref="PostgresStorageDialect{TId}"/>'s
    /// <c>SetParameterType</c> is stream-identity-independent, but the closed
    /// generic is chosen to match the stream identity for clarity.
    /// </summary>
    private static IStorageDialect ResolveStorageDialect(EventGraph graph)
        => graph.StreamIdentity == StreamIdentity.AsGuid
            ? PostgresStorageDialect<System.Guid>.Instance
            : PostgresStorageDialect<string>.Instance;

    /// <summary>
    /// Picks the <see cref="IEventMetadataBinder"/> for each column past the
    /// core slice (id, stream_id/key, version, data, type, tenant_id,
    /// mt_dotnet_type). Order matches the dialect's column ordering, so the
    /// operation's per-column bind sequence (inlined core writes + metadata
    /// binder loop) stays aligned with the SQL.
    /// </summary>
    private static IEventMetadataBinder[] SelectRichMetadataBinders(
        IReadOnlyList<IEventTableColumn> orderedColumns, IStorageDialect dialect)
    {
        // Selection by column NAME (not CLR type) because Marten's event-store
        // column model uses a single generic `EventTableColumn` class for
        // most columns — the optional metadata columns
        // (headers / causation_id / correlation_id / user_name / tags) are
        // added via `events.Metadata.X` config objects, not as distinct
        // CLR types. Switching on Name is the stable contract.
        //
        // As each metadata axis lands its binder (#4416), its case here flips
        // from default-throw to a real binder. Any column name still in the
        // default branch throws NotSupportedException so we fail loudly
        // rather than silently mismatch parameter count vs column count.
        var binders = new List<IEventMetadataBinder>(8);

        foreach (var column in orderedColumns)
        {
            if (IsCoreColumn(column)) continue;

            switch (column.Name)
            {
                case "seq_id":
                case "mt_events_sequence":
                    binders.Add(new SequenceColumnBinder(dialect));
                    break;

                case "causation_id":
                    binders.Add(new CausationIdColumnBinder(dialect));
                    break;

                case "correlation_id":
                    binders.Add(new CorrelationIdColumnBinder(dialect));
                    break;

                case "user_name":
                    binders.Add(new UserNameColumnBinder(dialect));
                    break;

                case "headers":
                    // Write-side is wired (HeadersColumnBinder serializes via
                    // session.Serializer.ToJson). Read-side still throws on
                    // HeadersColumn.ReadValueSync because the IEventTableColumn
                    // read surface doesn't yet thread ISerializer. Tracked as
                    // #4416 part 2.
                    binders.Add(new HeadersColumnBinder(dialect));
                    break;

                // TODO (#4416): remaining binders:
                //   "timestamp"     → TimestampColumnBinder (server-set via now() in some modes; read-back capable)
                //   "tags"          → TagsColumnBinder (HSTORE; Postgres-specific)
                //   "is_skipped"    → IsSkippedColumnBinder (depends on EnableEventSkippingInProjectionsOrSubscriptions)

                default:
                    throw new NotSupportedException(
                        $"No closed-shape Rich-mode binder for the '{column.Name}' column. " +
                        $"This event-store configuration (e.g., tags / event-skipping) " +
                        $"isn't covered yet by the closed-shape hierarchy — disable the relevant " +
                        $"StoreOptions.Events.Metadata or DcbStorageMode flag, or wait for the binder to land per #4416.");
            }
        }

        return binders.ToArray();
    }

    /// <summary>
    /// "Core" columns are the ones whose writes get inlined directly in
    /// <see cref="Rich.RichAppendEventOperation.ConfigureCommand"/> — always
    /// present, always bound as scalars, no configuration variance.
    /// Everything else is treated as metadata and routes through
    /// <see cref="IEventMetadataBinder"/>.
    /// </summary>
    /// <remarks>
    /// MUST stay in lockstep with the inlined-bind list in
    /// <see cref="Rich.RichAppendEventOperation.ConfigureCommand"/>. Adding
    /// a column here without an inlined bind (or vice versa) leaves the
    /// parameter count off by one against the SQL prefix's column list.
    /// </remarks>
    private static bool IsCoreColumn(IEventTableColumn column) =>
        column.Name is "id" or "stream_id" or "stream_key" or "version"
            or "data" or "bdata" or "type" or "tenant_id" or "mt_dotnet_type"
            or "timestamp";

    /// <summary>
    /// Builds the SQL prefix <c>select {schema}.mt_quick_append_events(</c>.
    /// The trailing parameter list and closing <c>)</c> are appended by the
    /// operation's <c>ConfigureCommand</c> via <c>IGroupedParameterBuilder</c>.
    /// </summary>
    /// <remarks>
    /// The function signature is generated in
    /// <see cref="QuickAppendEventFunction.WriteCreateStatement"/> based on
    /// the configured metadata + tag-type axes; the closed-shape operation
    /// reads the same axes off the descriptor flags
    /// (<see cref="QuickEventStorageDescriptor.HasCausationId"/> etc.) to
    /// emit parameters in matching order.
    /// </remarks>
    private static string BuildQuickAppendEventsSql(EventGraph graph, bool serverTimestamps)
    {
        // serverTimestamps is implicit in the descriptor type (the operation
        // calls writeTimestamps when on QuickWithServerTimestamps), so we
        // don't bake the flag into the SQL prefix here — only the SQL
        // function signature on the database needs to know, and that's the
        // QuickAppendEventFunction's responsibility, not the dialect's.
        _ = serverTimestamps;
        return $"select {graph.DatabaseSchemaName}.mt_quick_append_events(";
    }

    /// <summary>
    /// Read-only convenience for the InsertStream SQL summary used by the
    /// descriptor's <c>InsertStreamSql</c> property. The actual SQL is
    /// produced per-call by
    /// <see cref="BuildInsertStreamCommandConfigurer"/>; this string is
    /// just informational / diagnostic.
    /// </summary>
    private static string BuildInsertStreamSql(EventGraph graph) =>
        $"insert into {graph.DatabaseSchemaName}.{StreamsTable.TableName} (...) values (...)";

    /// <summary>
    /// Symmetric informational summary for UpdateStreamVersion. The
    /// <see cref="BuildUpdateStreamVersionCommandConfigurer"/> closure
    /// produces the actual SQL.
    /// </summary>
    private static string BuildUpdateStreamVersionSql(EventGraph graph) =>
        $"update {graph.DatabaseSchemaName}.{StreamsTable.TableName} set version = ... where ... returning version";

    /// <summary>
    /// The <c>select version from {schema}.mt_streams where id = </c> prefix used by the
    /// AssertStreamVersion (AlwaysEnforceConsistency, zero-events) path. The
    /// AssertStreamVersion operation appends the identity parameter, and — for the
    /// conjoined variant — the trailing <c>and tenant_id = $N</c> predicate (#4803).
    /// </summary>
    private static string BuildAssertStreamVersionSql(EventGraph graph) =>
        $"select version from {graph.DatabaseSchemaName}.{StreamsTable.TableName} where id = ";

    /// <summary>
    /// #4968: vend the shared Weasel.Storage.Events auxiliary-operation seam. Marten routes the stream
    /// ARCHIVE operation through it, and (marten#5476) its reverse behind
    /// <c>IEventStoreOperations.UnArchiveStream</c> as the same slot with <c>archived: false</c>, single-sourcing the invocation contract with Polecat, and (marten#5673)
    /// the stream hard delete behind <c>IEventStoreOperations.TombstoneStream</c>. Progression stays
    /// Marten-local and is intentionally left null:
    /// <list type="bullet">
    /// <item>TombstoneStream — filled with <see cref="DeleteStreamOperation"/>, which deletes the stream's
    /// tag rows, events and stream row. Do not confuse it with Marten's own <see cref="EstablishTombstoneStream"/>,
    /// which ESTABLISHES the sequence-gap bookkeeping stream (keyed only by tenant, no stream id) and has
    /// nothing to do with this slot; that is why the operation is not named after it.</item>
    /// <item>Progression — Marten's <see cref="Marten.Events.Daemon.Progress.UpdateProjectionProgress"/>
    /// guards its update with the sequence FLOOR (<c>where last_seq_id = floor</c>), which the seam's
    /// <c>UpdateProgress(name, sequence, upsert)</c> factory signature cannot carry; routing it would drop
    /// the optimistic-concurrency guard.</item>
    /// </list>
    /// </summary>
    public EventAuxiliaryOperations BuildAuxiliaryOperations(EventRegistry registry)
    {
        var graph = (EventGraph)registry;
        return new EventAuxiliaryOperations(
            // marten#5476: archived: false is IEventStoreOperations.UnArchiveStream, which calls
            // mt_unarchive_stream rather than mt_archive_stream.
            ArchiveStream: (streamId, tenantId, archived) =>
                new ArchiveStreamOperation(graph, streamId, archived) { TenantId = tenantId },
            TombstoneStream: (streamId, tenantId) => new DeleteStreamOperation(graph, streamId, tenantId));
    }
}
