#nullable enable
using System;
using JasperFx.Events;
using Marten.Events.Operations;
using Marten.Internal;
using Weasel.Postgresql;

namespace Marten.EventStorage.Quick;

/// <summary>
/// Closed-shape <see cref="QuickAppendEventsOperationBase"/> for the Quick
/// (batched) append path. Calls the <c>mt_quick_append_events</c> server
/// function with one <see cref="NpgsqlTypes.NpgsqlDbType.Array"/> parameter
/// per column, carrying one value per event in the stream. The base
/// class's <c>Postprocess</c> walks the returned long[] and assigns
/// server-generated versions + sequences back onto each event.
/// </summary>
/// <remarks>
/// <para>
/// W4 #4414. Source-gen (W5) emits this exact pattern per
/// <c>(stream-identity, metadata-flags, tag-types)</c> tuple — the
/// closed-shape v9 hand-write uses descriptor flags + the existing
/// protected helpers on <see cref="QuickAppendEventsOperationBase"/>
/// (<c>writeId</c> / <c>writeKey</c> / <c>writeBasicParameters</c> /
/// <c>writeCausationIds</c> / etc.) so the per-batch column rentals +
/// Postprocess sequence assignment carry over unchanged.
/// </para>
/// <para>
/// The Events property gets populated by <c>QuickEventAppender</c> after
/// construction so the base's Postprocess can check
/// <see cref="EventGraph.UseMandatoryStreamTypeDeclaration"/>.
/// </para>
/// </remarks>
internal sealed class QuickAppendEventsOperation: QuickAppendEventsOperationBase
{
    private readonly QuickEventStorageDescriptor _descriptor;

    private readonly Func<IEvent, JasperFx.Events.IEventBinarySerializer?> _binarySerializerFor;

    public QuickAppendEventsOperation(QuickEventStorageDescriptor descriptor, StreamAction stream,
        Func<IEvent, JasperFx.Events.IEventBinarySerializer?> binarySerializerFor)
        : base(stream)
    {
        _descriptor = descriptor;
        _binarySerializerFor = binarySerializerFor;
    }

    public override void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        builder.Append(_descriptor.QuickAppendEventsSql);

        var pb = builder.CreateGroupedParameterBuilder(',');

        // Stream identifier — first positional arg of mt_quick_append_events.
        if (_descriptor.IsGuidStreamIdentity)
            writeId(pb);
        else
            writeKey(pb);

        // Always-on: aggregate type, tenant id, event_ids[], event_types[],
        // dotnet_types[], bodies[], bdatas[]. Bodies are serialized via the
        // session serializer to a sized UTF-8 byte[] (no intermediate string
        // alloc) for JSON events; binary events (#4515) get a {} JSON
        // placeholder in bodies and their bytes in the parallel bdatas[].
        // #5731: binary events are written into a pooled buffer owned by this operation rather than
        // through the descriptor's byte[]-returning SerializeEventBdata.
        writeBasicParametersWithPooledBdata(pb, session, _binarySerializerFor);

        // Configuration-gated metadata column arrays. Order MUST match the
        // dialect's QuickAppendEventFunction.WriteCreateStatement column
        // ordering: causation_ids, correlation_ids, headers, user_names,
        // [timestamps in the server-timestamps variant], tag arrays.
        if (_descriptor.HasCausationId) writeCausationIds(pb);
        if (_descriptor.HasCorrelationId) writeCorrelationIds(pb);
        if (_descriptor.HasHeaders) writeHeaders(pb, session);
        if (_descriptor.HasUserName) writeUserNames(pb, session);

        // DCB tag-array writes (non-HStore mode). Each registered TagType
        // contributes one varchar[] parameter.
        // #6490: the tag arrays, and so every argument after them, are bound by name, because the order of the
        // tag types is not fixed between programs. A positional call against a function another program
        // generated would put one tag type's values into another's table.
        if (_descriptor.HasTagWrites)
        {
            writeAllTagValuesByName(builder);
            writeExpectedVersionByName(builder, _descriptor.UseBigIntEvents);
            builder.Append(")");
            return;
        }

        if (writesHstoreTags) writeHstoreTagValues(pb);

        // #4614 / #4765: the trailing optimistic-concurrency parameter is now
        // always on the function signature (default NULL). Every Quick append —
        // partitioned or not, optimistic or not — routes through this bulk
        // operation, so always bind it. The bulk function's NULL-check
        // short-circuits when the stream isn't an optimistic append, and binds
        // the caller's ExpectedVersionOnServer otherwise so the version check
        // (MT003) happens server-side BEFORE any nextval — closing the
        // sequence-gap-on-OCC-loss hazard from #4749.
        writeExpectedVersion(pb, _descriptor.UseBigIntEvents);

        builder.Append(")");
    }
}
