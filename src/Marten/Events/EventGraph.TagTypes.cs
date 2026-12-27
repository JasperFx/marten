using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using JasperFx.Events;
using JasperFx.Events.Tags;

namespace Marten.Events;

// #6331: a tag table stores a tag's inner value in a column of its own type, so only the inner types Marten can map
// to a PostgreSQL column (EventTagTable) are usable, and anything else is refused where it is registered. #6341 adds
// DateOnly, stored in a date column and written as text in TagValueCodec's yyyy-MM-dd. Since jasperfx#1526 the check is
// EventRegistry's own (CanStoreTagValueType, AssertTagTypesAreSupported, ProjectionsForTagDiscovery); the public members
// below stay, forwarding, until a major version.
public partial class EventGraph
{
    private const string RegisterTagTypeUnreferencedCode =
        "Discovers the tag type's inner value by reflecting over its members (TagTypeRegistration.Create). Under trimming or Native AOT use RegisterTagType<TTag, TInner>(unwrapper), backed by TagTypeRegistration.FromUnwrapper.";

    private const string RegisterTagTypeDynamicCode =
        "Closes TagTypeRegistration<TTag, TInner> with MakeGenericType (TagTypeRegistration.Create). Under Native AOT use RegisterTagType<TTag, TInner>(unwrapper), backed by TagTypeRegistration.FromUnwrapper.";

    /// <summary>
    ///     The inner value types a DCB tag can wrap in Marten: each one maps to the column type of the tag's table.
    /// </summary>
    /// <remarks>
    ///     #6341: the shared list, <see cref="TagValueCodec.SupportedValueTypes" />: string, Guid, int, long, short and
    ///     DateOnly (a <c>date</c> column). The same list as <see cref="EventRegistry.StorableTagValueTypes" />.
    /// </remarks>
    public static IReadOnlyList<Type> SupportedTagValueTypes => TagValueCodec.SupportedValueTypes;

    /// <summary>
    ///     Whether a tag type wrapping <paramref name="simpleType" /> can be stored by Marten.
    /// </summary>
    public static bool IsSupportedTagValueType(Type simpleType)
    {
        return TagValueCodec.SupportedValueTypes.Contains(simpleType);
    }

    /// <inheritdoc cref="EventRegistry.RegisterTagType{TTag}()" />
    /// <exception cref="InvalidOperationException">
    ///     The tag's inner value is not one of <see cref="SupportedTagValueTypes" />
    /// </exception>
    [RequiresUnreferencedCode(RegisterTagTypeUnreferencedCode)]
    [RequiresDynamicCode(RegisterTagTypeDynamicCode)]
    public new ITagTypeRegistration RegisterTagType<TTag>() where TTag : notnull => base.RegisterTagType<TTag>();

    /// <inheritdoc cref="EventRegistry.RegisterTagType{TTag}(string)" />
    /// <exception cref="InvalidOperationException">
    ///     The tag's inner value is not one of <see cref="SupportedTagValueTypes" />
    /// </exception>
    [RequiresUnreferencedCode(RegisterTagTypeUnreferencedCode)]
    [RequiresDynamicCode(RegisterTagTypeDynamicCode)]
    public new ITagTypeRegistration RegisterTagType<TTag>(string tableSuffix) where TTag : notnull
        => base.RegisterTagType<TTag>(tableSuffix);

    /// <inheritdoc cref="EventRegistry.RegisterTagType{TTag, TInner}(Func{TTag, TInner}, string)" />
    /// <exception cref="InvalidOperationException">
    ///     <typeparamref name="TInner" /> is not one of <see cref="SupportedTagValueTypes" />
    /// </exception>
    public new ITagTypeRegistration RegisterTagType<TTag, TInner>(Func<TTag, TInner> unwrapper,
        string? tableSuffix = null) where TTag : notnull
        => base.RegisterTagType(unwrapper, tableSuffix);
}
