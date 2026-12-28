#nullable enable
using System;
using JasperFx.Events;
using Marten.Events.Operations;
using Marten.Internal;
using Weasel.Postgresql;

namespace Marten.EventStorage.QuickWithServerTimestamps;

/// <summary>
/// Closed-shape <see cref="QuickAppendEventsOperationBase"/> for the
/// <c>QuickWithServerTimestamps</c> append path. Adds one extra parameter
/// to the <c>mt_quick_append_events</c> call — the per-event timestamp
/// array — and otherwise binds the same column arrays as
/// <see cref="Quick.QuickAppendEventsOperation"/>.
/// </summary>
/// <remarks>
/// <para>
/// W4 #4415. Despite the name, the client sends the timestamps (from
/// <see cref="IEvent.Timestamp"/>) — the function uses
/// <c>timestamps[index]</c> when this mode is on, vs the default Quick
/// path's server-side <c>now()</c> (#6418). See
/// <c>QuickAppendEventFunction.WriteCreateStatement</c>.
/// </para>
/// </remarks>
internal sealed class QuickAppendEventsWithServerTimestampsOperation: QuickAppendEventsOperationBase
{
    private readonly QuickWithServerTimestampsEventStorageDescriptor _descriptor;

    private readonly Func<IEvent, JasperFx.Events.IEventBinarySerializer?> _binarySerializerFor;

    public QuickAppendEventsWithServerTimestampsOperation(
        QuickWithServerTimestampsEventStorageDescriptor descriptor, StreamAction stream,
        Func<IEvent, JasperFx.Events.IEventBinarySerializer?> binarySerializerFor)
        : base(stream)
    {
        _descriptor = descriptor;
        _binarySerializerFor = binarySerializerFor;
    }

    public override void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        builder.Append(_descriptor.QuickAppendEventsWithServerTimestampsSql);

        var pb = builder.CreateGroupedParameterBuilder(',');

        if (_descriptor.IsGuidStreamIdentity)
            writeId(pb);
        else
            writeKey(pb);

        // #4515 Phase 2: SerializeEventBdata gives the binary bytes per event
        // (null for JSON events). Appends a bdatas bytea[] parameter right
        // after bodies in the function call.
        // #5731: binary events are written into a pooled buffer owned by this operation rather than
        // through the descriptor's byte[]-returning SerializeEventBdata.
        writeBasicParametersWithPooledBdata(pb, session, _binarySerializerFor);

        // Order MUST match the dialect's function-signature ordering:
        // metadata columns first, then timestamps, then tag arrays.
        // See QuickAppendEventFunction.WriteCreateStatement.
        if (_descriptor.HasCausationId) writeCausationIds(pb);
        if (_descriptor.HasCorrelationId) writeCorrelationIds(pb);
        if (_descriptor.HasHeaders) writeHeaders(pb, session);
        if (_descriptor.HasUserName) writeUserNames(pb, session);

        // The one divergence from the no-server-timestamps Quick path:
        // the per-event timestamp array.
        writeTimestamps(pb);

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

        // #4614 / #4765: trailing optimistic-concurrency parameter, now always
        // on the function signature (default NULL) and always bound. See
        // QuickAppendEventsOperation for the full rationale.
        writeExpectedVersion(pb, _descriptor.UseBigIntEvents);

        builder.Append(")");
    }
}
