#nullable enable
using JasperFx.Events;
using Marten.Events;

namespace Marten.Exceptions;

/// <summary>
///     marten#6325: thrown when <see cref="EventGraph.UseMandatoryStreamTypeDeclaration" /> is on and a plain
///     <c>Append</c> that declares no aggregate type would start a new stream. It is a
///     <see cref="NonExistentStreamException" />, so existing catches keep working, but its message says what
///     actually happened instead of the base message, which names <c>AppendOptimistic</c> and
///     <c>AppendExclusive</c> (neither of which was called).
/// </summary>
/// <remarks>
///     Derives from the JasperFx type rather than <see cref="MartenException" /> for the same reason as
///     <see cref="DefaultTenantUsageDisabledException" />: a store-agnostic catch has to see it.
/// </remarks>
internal sealed class MandatoryStreamTypeAppendException: NonExistentStreamException
{
    public MandatoryStreamTypeAppendException(object id)
        : base(
            $"Event stream '{id}' does not exist, and this Append would start it without a stream type. " +
            $"{nameof(EventGraph.UseMandatoryStreamTypeDeclaration)} requires every new stream to declare its stream type: " +
            "start it with StartStream<T>(), or set the aggregate type on the append (StreamAction.AggregateType) before saving.",
            id)
    {
        HelpLink = MartenErrorReference.StreamTypeMissing;
    }
}
