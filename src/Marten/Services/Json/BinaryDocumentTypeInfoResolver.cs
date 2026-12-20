#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Marten.Metadata;

namespace Marten.Services.Json;

/// <summary>
///     #6351: keeps <see cref="IBinaryDocument.BinaryData" /> out of the JSON that System.Text.Json writes and
///     reads, for every type implementing <see cref="IBinaryDocument" />. The bytes live in the document table's
///     <c>mt_binary</c> column instead.
/// </summary>
/// <remarks>
///     <para>
///         A <c>[JsonIgnore]</c> on the interface member would not reach the implementing class, and nulling the
///         member out around serialization is neither thread safe nor kind to the identity map, so the property is
///         dropped from the type's contract instead. This works the same over the reflection resolver and over a
///         source-generated <see cref="System.Text.Json.Serialization.JsonSerializerContext" />.
///     </para>
///     <para>
///         <see cref="SystemTextJsonSerializer" /> wraps its options' resolver in this one at construction and
///         after every <c>Configure()</c> / <c>UseTypeInfoResolver()</c>, so replacing the resolver through those
///         keeps the exclusion.
///     </para>
/// </remarks>
internal sealed class BinaryDocumentTypeInfoResolver: IJsonTypeInfoResolver
{
    private BinaryDocumentTypeInfoResolver(IJsonTypeInfoResolver inner)
    {
        Inner = inner;
    }

    public IJsonTypeInfoResolver Inner { get; }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The reflection resolver is created only when JsonSerializer.IsReflectionEnabledByDefault is true, which is exactly when System.Text.Json itself would fall back to it for options with no resolver. With reflection disabled (the AOT default) a null resolver stays null.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "The reflection resolver is created only when JsonSerializer.IsReflectionEnabledByDefault is true, which is exactly when System.Text.Json itself would fall back to it for options with no resolver. With reflection disabled (the AOT default) a null resolver stays null.")]
    public static IJsonTypeInfoResolver? Wrap(IJsonTypeInfoResolver? resolver)
    {
        if (resolver is BinaryDocumentTypeInfoResolver)
        {
            return resolver;
        }

        if (resolver is null)
        {
            // Leave a null resolver alone where System.Text.Json would refuse to fall back to reflection, so the
            // missing-resolver error an AOT application gets is the one it would have gotten anyway.
            if (!JsonSerializer.IsReflectionEnabledByDefault)
            {
                return null;
            }

            resolver = new DefaultJsonTypeInfoResolver();
        }

        return new BinaryDocumentTypeInfoResolver(resolver);
    }

    public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
    {
        var typeInfo = Inner.GetTypeInfo(type, options);
        if (typeInfo is { Kind: JsonTypeInfoKind.Object } && typeof(IBinaryDocument).IsAssignableFrom(type))
        {
            removeBinaryData(typeInfo, options);
        }

        return typeInfo;
    }

    private static void removeBinaryData(JsonTypeInfo typeInfo, JsonSerializerOptions options)
    {
        var jsonName = options.PropertyNamingPolicy?.ConvertName(nameof(IBinaryDocument.BinaryData))
                       ?? nameof(IBinaryDocument.BinaryData);

        for (var i = typeInfo.Properties.Count - 1; i >= 0; i--)
        {
            var property = typeInfo.Properties[i];
            if (property.PropertyType != typeof(byte[]))
            {
                continue;
            }

            var isBinaryData = property.AttributeProvider is MemberInfo member
                ? member.Name == nameof(IBinaryDocument.BinaryData)
                : property.Name == jsonName;

            if (isBinaryData)
            {
                typeInfo.Properties.RemoveAt(i);
            }
        }
    }
}
