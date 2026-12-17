#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace Marten.Services.Json;

/// <summary>
///     #6328: reads and writes a C# union (.NET 11) with Newtonsoft.Json.
/// </summary>
/// <remarks>
///     <para>
///         Json.NET sees a union as a struct with one get-only property, <c>Value</c>. Without this converter it
///         writes <c>{"Value": {...}}</c>, cannot set <c>Value</c> back, and reads every union as the default
///         union. Loading a document and storing it again then overwrote the stored case with <c>null</c>, with
///         no error at any step.
///     </para>
///     <para>
///         This converter keeps the shape Json.NET already wrote, <c>{"Value": case}</c>, so rows stored before
///         it existed read back too. It writes the case's type as <c>$type</c> (an object case) or as
///         <c>{"$type": ..., "$value": ...}</c> (a primitive case whose JSON kind another case shares), whatever
///         <see cref="TypeNameHandling" /> is, because a union's stored JSON has no other way to say which case
///         it holds. A <c>$type</c> is only ever matched against the union's own case types.
///     </para>
///     <para>
///         When a stored case carries no <c>$type</c>, it is read by its JSON kind if exactly one case has that
///         kind. Otherwise reading throws a <see cref="JsonSerializationException" /> rather than hand back a
///         default union that the next save would store.
///     </para>
///     <para>
///         Marten's LINQ support for union members still needs System.Text.Json, which writes the bare case.
///     </para>
/// </remarks>
public sealed class JsonNetUnionConverter: JsonConverter
{
    private const string TypeProperty = "$type";
    private const string ValueProperty = "$value";

    /// <summary>
    ///     Writes the case type, so the union can be read back. Used by Marten's document serializer.
    /// </summary>
    public static readonly JsonNetUnionConverter Instance = new(true);

    /// <summary>
    ///     Writes no type metadata, for Marten's "clean" JSON that is never read back.
    /// </summary>
    public static readonly JsonNetUnionConverter WithoutTypes = new(false);

    private readonly bool _writeCaseTypes;

    private JsonNetUnionConverter(bool writeCaseTypes)
    {
        _writeCaseTypes = writeCaseTypes;
    }

    public override bool CanConvert(Type objectType)
    {
        return (Nullable.GetUnderlyingType(objectType) ?? objectType).IsUnion();
    }

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
    {
        if (value == null)
        {
            writer.WriteNull();
            return;
        }

        var unionType = value.GetType();
        var caseValue = caseOf(value);

        writer.WriteStartObject();
        writer.WritePropertyName(valuePropertyName(serializer));

        if (caseValue == null)
        {
            writer.WriteNull();
        }
        else
        {
            var token = JToken.FromObject(caseValue, serializer);
            if (_writeCaseTypes)
            {
                token = withCaseType(unionType, caseValue.GetType(), token);
            }

            token.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue,
        JsonSerializer serializer)
    {
        var underlying = Nullable.GetUnderlyingType(objectType);
        var unionType = underlying ?? objectType;

        if (reader.TokenType == JsonToken.Null)
        {
            return underlying != null ? null : Activator.CreateInstance(unionType);
        }

        var token = JToken.Load(reader);

        // {"Value": case} is what this converter and Json.NET without it both write. A bare case is read too, as
        // System.Text.Json writes one.
        var stored = token is JObject { Count: 1 } wrapper &&
                     wrapper.Properties().Single() is { } only &&
                     only.Name.Equals("Value", StringComparison.OrdinalIgnoreCase)
            ? only.Value
            : token;

        if (stored.Type == JTokenType.Null)
        {
            return Activator.CreateInstance(unionType);
        }

        var caseValue = readCase(unionType, stored, serializer);
        return UnionTypes.Wrap(unionType, caseValue);
    }

    private static object? caseOf(object union)
    {
#if NET11_0_OR_GREATER
        return ((System.Runtime.CompilerServices.IUnion)union).Value;
#else
        return null;
#endif
    }

    private static string valuePropertyName(JsonSerializer serializer)
    {
        return serializer.ContractResolver is DefaultContractResolver resolver
            ? resolver.GetResolvedPropertyName("Value")
            : "Value";
    }

    private static JToken withCaseType(Type unionType, Type caseType, JToken token)
    {
        if (token is JObject obj)
        {
            if (!obj.ContainsKey(TypeProperty))
            {
                obj.AddFirst(new JProperty(TypeProperty, caseTypeName(caseType)));
            }

            return obj;
        }

        // A primitive case is left bare only when its JSON kind alone says which case it is on the way back in
        var kind = kindOf(token);
        var recordType = kindOf(caseType) != kind || unionType.CaseTypes().Count(x => kindOf(x) == kind) > 1;

        return recordType
            ? new JObject { [TypeProperty] = caseTypeName(caseType), [ValueProperty] = token }
            : token;
    }

    private static object readCase(Type unionType, JToken stored, JsonSerializer serializer)
    {
        var cases = unionType.CaseTypes();

        if (stored is JObject obj && obj[TypeProperty] is JValue { Type: JTokenType.String } typeName)
        {
            var caseType = matchCase(cases, (string)typeName!) ?? throw new JsonSerializationException(
                $"The stored {unionType.ShortNameInCode()} names the case '{typeName}', which is not one of its cases "
                + $"({string.Join(", ", cases.Select(x => x.ShortNameInCode()))}).");

            if (obj.ContainsKey(ValueProperty))
            {
                return obj[ValueProperty]!.ToObject(caseType, serializer)!;
            }

            var withoutType = (JObject)obj.DeepClone();
            withoutType.Remove(TypeProperty);
            return withoutType.ToObject(caseType, serializer)!;
        }

        var kind = kindOf(stored);
        var candidates = cases.Where(x => kindOf(x) == kind).ToArray();
        if (candidates.Length == 1)
        {
            return stored.ToObject(candidates[0], serializer)!;
        }

        throw new JsonSerializationException(
            $"Marten cannot tell which case of {unionType.ShortNameInCode()} the stored JSON {kind} holds: "
            + (candidates.Length == 0
                ? "no case is written as one."
                : $"{string.Join(" and ", candidates.Select(x => x.ShortNameInCode()))} are all written as one, and the stored value has no $type. ")
            + "Store the document again with Marten.Newtonsoft 10.4 or later, which records the case.");
    }

    private static Type? matchCase(IReadOnlyList<Type> cases, string typeName)
    {
        var name = typeName.Trim();
        foreach (var caseType in cases)
        {
            if (name == caseTypeName(caseType) || name == caseType.AssemblyQualifiedName || name == caseType.FullName)
            {
                return caseType;
            }
        }

        // Json.NET's own $type for a generic case spells its arguments in its own format, so fall back to the
        // name without the assembly
        var withoutAssembly = typeNameWithoutAssembly(name);
        return cases.FirstOrDefault(x => x.FullName == withoutAssembly);
    }

    private static string caseTypeName(Type caseType)
    {
        return $"{caseType.FullName}, {caseType.Assembly.GetName().Name}";
    }

    private static string typeNameWithoutAssembly(string name)
    {
        // The assembly follows the first comma outside the brackets of a generic type's arguments
        var depth = 0;
        for (var i = 0; i < name.Length; i++)
        {
            switch (name[i])
            {
                case '[':
                    depth++;
                    break;
                case ']':
                    depth--;
                    break;
                case ',' when depth == 0:
                    return name[..i].Trim();
            }
        }

        return name;
    }

    private enum Kind
    {
        Object,
        Array,
        String,
        Number,
        Boolean,
        Other
    }

    private static Kind kindOf(JToken token) => token.Type switch
    {
        JTokenType.Object => Kind.Object,
        JTokenType.Array => Kind.Array,
        JTokenType.Integer or JTokenType.Float => Kind.Number,
        JTokenType.Boolean => Kind.Boolean,
        JTokenType.String or JTokenType.Date or JTokenType.Guid or JTokenType.Uri or JTokenType.TimeSpan
            or JTokenType.Bytes => Kind.String,
        _ => Kind.Other
    };

    private static Kind kindOf(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type == typeof(bool)) return Kind.Boolean;
        if (type == typeof(string) || type == typeof(char) || type == typeof(Guid) || type == typeof(DateTime)
            || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeOnly)
            || type == typeof(TimeSpan) || type == typeof(Uri) || type == typeof(byte[]))
        {
            return Kind.String;
        }

        // Json.NET writes an enum as its number unless a StringEnumConverter is configured, in which case the
        // written kind differs from this one and the case records its type
        if (type.IsEnum) return Kind.Number;

        if (type == typeof(decimal) || type == typeof(Half) || type == typeof(Int128) || type == typeof(UInt128)
            || type.IsPrimitive)
        {
            return Kind.Number;
        }

        if (type.IsUnion()) return Kind.Other;

        return typeof(IEnumerable).IsAssignableFrom(type) && !typeof(IDictionary).IsAssignableFrom(type)
            ? Kind.Array
            : Kind.Object;
    }
}
