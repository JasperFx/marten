using JasperFx.Core;
using JasperFx.Events;

namespace Marten.Events;

internal static class StreamActionStreamTypeExtensions
{
    /// <summary>
    ///     marten#6325: whether this action declares the type of the stream it writes to. Under
    ///     <see cref="EventGraph.UseMandatoryStreamTypeDeclaration" /> that is what lets an <c>Append</c> start a
    ///     stream that does not exist yet, as <c>StartStream&lt;T&gt;</c> does: the new <c>mt_streams</c> row
    ///     records the type either way. <c>AggregateTypeName</c> is checked too because it is what is
    ///     actually written, and a caller may have round-tripped an already-prepared action.
    /// </summary>
    public static bool HasDeclaredStreamType(this StreamAction stream)
    {
        return stream.AggregateType != null || stream.AggregateTypeName.IsNotEmpty();
    }
}
