#nullable enable
using System;
using System.Buffers;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using Marten.Services.Json;
using Marten.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using Npgsql;
using NpgsqlTypes;
using Weasel.Core;

namespace Marten.Services;

/// <summary>
///     Serialization with Newtonsoft.Json
/// </summary>
public class JsonNetSerializer: ISerializer, IMemberAwareSerializer
{
    private readonly ArrayPool<char> _charPool = ArrayPool<char>.Create();

    private readonly JsonSerializerSettings _cleanSettings = new()
    {
        TypeNameHandling = TypeNameHandling.None,
        DateFormatHandling = DateFormatHandling.IsoDateFormat,
        ContractResolver = new JsonNetContractResolver(),

        // #6328: a C# union round-trips instead of reading back as the default union
        Converters = { JsonNetUnionConverter.WithoutTypes }
    };

    private readonly Lazy<JsonSerializer> _clean;

    private readonly JsonArrayPool<char> _jsonArrayPool;

    #region sample_newtonsoft-configuration

    private readonly JsonSerializerSettings _serializerSettings = new()
    {
        TypeNameHandling = TypeNameHandling.Auto,

        // ISO 8601 formatting of DateTime's is mandatory
        DateFormatHandling = DateFormatHandling.IsoDateFormat,
        MetadataPropertyHandling = MetadataPropertyHandling.ReadAhead,
        ContractResolver = new JsonNetContractResolver(),

        // TypeNameHandling.Auto would otherwise record a lazy LINQ iterator's concrete type,
        // which cannot be reconstructed -- the document writes cleanly and then fails every
        // read. See #5076.
        // #6328: a C# union round-trips instead of reading back as the default union, which the next
        // save then stored over the real case.
        Converters = { JsonNetLazyEnumerableConverter.Instance, JsonNetUnionConverter.Instance }
    };

    #endregion

    private readonly Lazy<JsonSerializer> _serializer;

    private readonly JsonSerializerSettings _withTypesSettings = new()
    {
        TypeNameHandling = TypeNameHandling.Objects,
        DateFormatHandling = DateFormatHandling.IsoDateFormat,
        ContractResolver = new JsonNetContractResolver(),

        // Objects mode stamps $type onto everything, so a lazy LINQ sequence reaching this
        // path -- PatchOperation writes polymorphic patch values through it -- hits the same
        // unreadable-$type problem as the document serializer. See #5076.
        Converters = { JsonNetLazyEnumerableConverter.Instance, JsonNetUnionConverter.Instance }
    };

    private readonly Lazy<JsonSerializer> _withTypes;

    private Casing _casing = Casing.Default;
    private CollectionStorage _collectionStorage = CollectionStorage.Default;

    private EnumStorage _enumStorage = EnumStorage.AsInteger;
    private NonPublicMembersStorage _nonPublicMembersStorage;

    public JsonNetSerializer()
    {
        _jsonArrayPool = new JsonArrayPool<char>(_charPool);
        _clean = new(() => JsonSerializer.Create(_cleanSettings));
        _serializer = new(() => JsonSerializer.Create(_serializerSettings));
        _withTypes = new(() => JsonSerializer.Create(_withTypesSettings));
    }

    /// <summary>
    ///     Specify whether collections should be stored as json arrays (without type names)
    /// </summary>
    public CollectionStorage CollectionStorage
    {
        get => _collectionStorage;
        set
        {
            _collectionStorage = value;

            _serializerSettings.ContractResolver =
                new JsonNetContractResolver(Casing, _collectionStorage, NonPublicMembersStorage);
            _cleanSettings.ContractResolver = new JsonNetContractResolver(Casing, _collectionStorage, NonPublicMembersStorage);
        }
    }

    /// <summary>
    ///     Specify whether non public members should be used during deserialization
    /// </summary>
    public NonPublicMembersStorage NonPublicMembersStorage
    {
        get => _nonPublicMembersStorage;
        set
        {
            _nonPublicMembersStorage = value;

            if (_nonPublicMembersStorage.HasFlag(NonPublicMembersStorage.NonPublicDefaultConstructor))
            {
                _serializerSettings.ConstructorHandling = ConstructorHandling.AllowNonPublicDefaultConstructor;
            }

            _serializerSettings.ContractResolver =
                new JsonNetContractResolver(Casing, CollectionStorage, _nonPublicMembersStorage);
            _cleanSettings.ContractResolver = new JsonNetContractResolver(Casing, CollectionStorage, _nonPublicMembersStorage);
        }
    }

    public string ToJson(object? document)
    {
        var writer = new StringWriter();
        ToJson(document, writer);

        return writer.ToString();
    }

    public void WriteTo(IBufferWriter<byte> writer, object? value)
    {
        if (writer is null) throw new ArgumentNullException(nameof(writer));

        // JsonTextWriter writes chars to a TextWriter — wrap the IBufferWriter<byte> in a
        // BufferWriterStream and let a UTF-8 StreamWriter do the char→byte transcoding.
        // The leaveOpen flag on StreamWriter doesn't matter here because the surrounding
        // stream is a no-op on Dispose; the explicit Flush calls below guarantee bytes
        // are pushed to the IBufferWriter before WriteTo returns.
        using var stream = new BufferWriterStream(writer);
        // Skip the BOM by passing a UTF8Encoding(false) — we don't want a 0xEF 0xBB 0xBF
        // prefix in the middle of our JSON byte stream.
        using var streamWriter = new StreamWriter(stream, _utf8NoBom, bufferSize: 1024, leaveOpen: true);
        using var jsonWriter = new JsonTextWriter(streamWriter)
        {
            ArrayPool = _jsonArrayPool, CloseOutput = false, AutoCompleteOnClose = false
        };

        _serializer.Value.Serialize(jsonWriter, value);
        jsonWriter.Flush();
        streamWriter.Flush();
    }

    /// <summary>
    ///     marten#6537: write the value with the converter the contract of the member's type gives the member, such as
    ///     one of a <c>[JsonConverter]</c> on it, which is how Newtonsoft writes it as part of the document.
    /// </summary>
    bool IMemberAwareSerializer.TryWriteAsMember(IBufferWriter<byte> writer, MemberInfo member, object? value)
    {
        if (writer is null) throw new ArgumentNullException(nameof(writer));

        var serializer = _serializer.Value;
        var converter = converterFor(serializer, member);
        if (converter == null) return false;

        using var stream = new BufferWriterStream(writer);
        using var streamWriter = new StreamWriter(stream, _utf8NoBom, bufferSize: 1024, leaveOpen: true);
        using var jsonWriter = new JsonTextWriter(streamWriter)
        {
            ArrayPool = _jsonArrayPool, CloseOutput = false, AutoCompleteOnClose = false
        };

        // As Newtonsoft does for a member: a null value is written as null, without the converter
        if (value == null)
        {
            jsonWriter.WriteNull();
        }
        else
        {
            converter.WriteJson(jsonWriter, value, serializer);
        }

        jsonWriter.Flush();
        streamWriter.Flush();
        return true;
    }

    private static JsonConverter? converterFor(JsonSerializer serializer, MemberInfo member)
    {
        if (member is not (PropertyInfo or FieldInfo)) return null;

        var owner = member.ReflectedType ?? member.DeclaringType;
        if (owner == null) return null;

        // The contract resolver caches its contracts, so this is a lookup after the first patch of the type
        if (serializer.ContractResolver.ResolveContract(owner) is not JsonObjectContract contract) return null;

        var property = contract.Properties.FirstOrDefault(x =>
            x.UnderlyingName == member.Name && (x.DeclaringType == null || x.DeclaringType == member.DeclaringType));

        return property is { Ignored: false } ? property.Converter : null;
    }

    public void WriteToParameter(NpgsqlParameter parameter, object? value)
    {
        if (parameter is null) throw new ArgumentNullException(nameof(parameter));

        parameter.NpgsqlDbType = NpgsqlDbType.Jsonb;
        if (value is null)
        {
            parameter.Value = DBNull.Value;
            return;
        }

        // Serialize into a pooled buffer to avoid the intermediate StringWriter+char[]
        // path that ToJson takes, then snapshot a sized byte[] for Npgsql to retain
        // (the pooled buffer is returned on Dispose at end of method scope).
        using var buffer = new PooledByteBufferWriter();
        WriteTo(buffer, value);
        parameter.Value = buffer.ToSizedArray();
    }

    // UTF8Encoding(false) suppresses the BOM. Cached on the type because StreamWriter
    // copies the encoding's flags but doesn't keep a reference.
    private static readonly UTF8Encoding _utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public T FromJson<T>(Stream stream)
    {
        using var jsonReader = GetJsonTextReader(stream);

        return _serializer.Value.Deserialize<T>(jsonReader)!;
    }

    public T FromJson<T>(DbDataReader reader, int index)
    {
        using var textReader = reader.GetTextReader(index);
        using var jsonReader = GetJsonTextReader(textReader);

        return _serializer.Value.Deserialize<T>(jsonReader)!;
    }

    public ValueTask<T> FromJsonAsync<T>(Stream stream, CancellationToken cancellationToken = default)
    {
        return new ValueTask<T>(FromJson<T>(stream));
    }

    public ValueTask<T> FromJsonAsync<T>(DbDataReader reader, int index, CancellationToken cancellationToken = default)
    {
        return new ValueTask<T>(FromJson<T>(reader, index));
    }

    public object FromJson(Type type, Stream stream)
    {
        using var jsonReader = GetJsonTextReader(stream);

        return _serializer.Value.Deserialize(jsonReader, type)!;
    }

    public object FromJson(Type type, DbDataReader reader, int index)
    {
        using var textReader = reader.GetTextReader(index);
        using var jsonReader = GetJsonTextReader(textReader);

        return _serializer.Value.Deserialize(jsonReader, type)!;
    }

    public ValueTask<object> FromJsonAsync(Type type, Stream stream, CancellationToken cancellationToken = default)
    {
        return new ValueTask<object>(FromJson(type, stream));
    }

    public ValueTask<object> FromJsonAsync(Type type, DbDataReader reader, int index,
        CancellationToken cancellationToken = default)
    {
        return new ValueTask<object>(FromJson(type, reader, index));
    }

    public string ToCleanJson(object? document)
    {
        var writer = new StringWriter();

        _clean.Value.Serialize(writer, document);

        return writer.ToString();
    }

    public void WriteToCleanJson(IBufferWriter<byte> writer, object? value)
    {
        if (writer is null) throw new ArgumentNullException(nameof(writer));

        // Mirror WriteTo's transport but use _clean instead of _serializer so the
        // emitted bytes match ToCleanJson byte-for-byte.
        using var stream = new BufferWriterStream(writer);
        using var streamWriter = new StreamWriter(stream, _utf8NoBom, bufferSize: 1024, leaveOpen: true);
        using var jsonWriter = new JsonTextWriter(streamWriter)
        {
            ArrayPool = _jsonArrayPool, CloseOutput = false, AutoCompleteOnClose = false
        };

        _clean.Value.Serialize(jsonWriter, value);
        jsonWriter.Flush();
        streamWriter.Flush();
    }

    public string ToJsonWithTypes(object document)
    {
        var writer = new StringWriter();

        _withTypes.Value.Serialize(writer, document);

        return writer.ToString();
    }

    public void WriteToJsonWithTypes(IBufferWriter<byte> writer, object value)
    {
        if (writer is null) throw new ArgumentNullException(nameof(writer));
        if (value is null) throw new ArgumentNullException(nameof(value));

        // Mirror WriteTo's transport but use _withTypes so the emitted bytes match
        // ToJsonWithTypes byte-for-byte (TypeNameHandling.Objects $type metadata).
        using var stream = new BufferWriterStream(writer);
        using var streamWriter = new StreamWriter(stream, _utf8NoBom, bufferSize: 1024, leaveOpen: true);
        using var jsonWriter = new JsonTextWriter(streamWriter)
        {
            ArrayPool = _jsonArrayPool, CloseOutput = false, AutoCompleteOnClose = false
        };

        _withTypes.Value.Serialize(jsonWriter, value);
        jsonWriter.Flush();
        streamWriter.Flush();
    }

    /// <summary>
    ///     Specify whether .Net Enum values should be stored as integers or strings
    ///     within the Json document. Default is AsInteger.
    /// </summary>
    public EnumStorage EnumStorage
    {
        get => _enumStorage;
        set
        {
            _enumStorage = value;

            if (value == EnumStorage.AsString)
            {
                var converter = new StringEnumConverter();
                _serializerSettings.Converters.Add(converter);
                _cleanSettings.Converters.Add(converter);
            }
            else
            {
                _serializerSettings.Converters.RemoveAll(x => x is StringEnumConverter);
                _cleanSettings.Converters.RemoveAll(x => x is StringEnumConverter);
            }
        }
    }

    /// <summary>
    ///     Specify whether properties in the JSON document should use Camel or Pascal casing.
    /// </summary>
    public Casing Casing
    {
        get => _casing;
        set
        {
            _casing = value;

            _serializerSettings.ContractResolver =
                new JsonNetContractResolver(_casing, CollectionStorage, NonPublicMembersStorage);
            _cleanSettings.ContractResolver =
                new JsonNetContractResolver(_casing, CollectionStorage, NonPublicMembersStorage);
        }
    }

    public ValueCasting ValueCasting => ValueCasting.Relaxed;

    /// <summary>
    /// Configure the <see cref="JsonSerializerSettings"/> of the Newtonsoft serializer.
    /// </summary>
    /// <param name="configure"></param>
    public void Configure(Action<JsonSerializerSettings> configure)
    {
        configure(_cleanSettings);
        configure(_serializerSettings);
        configure(_withTypesSettings);

        _cleanSettings.TypeNameHandling = TypeNameHandling.None;
        _withTypesSettings.TypeNameHandling = TypeNameHandling.Objects;
    }

    private void ToJson(object? document, TextWriter writer)
    {
        using var jsonWriter = new JsonTextWriter(writer)
        {
            ArrayPool = _jsonArrayPool, CloseOutput = false, AutoCompleteOnClose = false
        };

        _serializer.Value.Serialize(jsonWriter, document);

        writer.Flush();
    }

    public JObject JObjectFromJson(Stream stream)
    {
        using var jsonReader = GetJsonTextReader(stream);

        return JObject.Load(jsonReader);
    }

    public JObject JObjectFromJson(DbDataReader reader, int index)
    {
        using var textReader = reader.GetTextReader(index);
        using var jsonReader = GetJsonTextReader(textReader);
        return JObject.Load(jsonReader);
    }

    /// <summary>
    ///     #5530. <c>DateParseHandling.None</c> is load-bearing: leave the token as a string and let the
    ///     serializer convert it to whatever the target member actually is.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <see cref="JsonTextReader" /> defaults to <c>DateParseHandling.DateTime</c>, and because Marten
    ///         constructs the reader itself the reader's default wins over anything on the settings. The reader
    ///         therefore converted every date token to a <see cref="DateTime" /> <b>before</b> the serializer
    ///         saw the target type, so a <see cref="DateTimeOffset" /> member was rebuilt from a
    ///         <c>DateTime</c> and silently acquired the HOST's local offset. Same instant, wrong offset:
    ///         <c>2026-03-15T08:30:00+00:00</c> read back as <c>+00:00</c> on a UTC machine and
    ///         <c>-05:00</c> on a machine in US Central.
    ///     </para>
    ///     <para>
    ///         That is a data-fidelity bug on its own, and it also breaks writes: a <c>DateTimeOffset</c>
    ///         duplicated column is <c>timestamp with time zone</c>, which Npgsql will only accept at offset
    ///         zero, so storing a loaded document threw <c>Cannot write DateTimeOffset with Offset=-05:00:00</c>
    ///         on any non-UTC host.
    ///     </para>
    ///     <para>
    ///         ⚠️ <b>Known cost, not yet resolved.</b> For <c>object</c>- and <c>dynamic</c>-typed members an
    ///         ISO-8601 string no longer materialises as a <see cref="DateTime" />, because nothing declares
    ///         that it is one — it arrives as a <see cref="string" />. That <em>breaks a deliberate
    ///         compatibility guarantee</em>: <c>SystemObjectNewtonsoftCompatibleConverter</c> exists precisely
    ///         so <c>SystemTextJsonSerializer</c> returns a <c>DateTime</c> here, to match Newtonsoft. Measured,
    ///         not assumed — STJ returns <c>DateTime</c> and this change makes Newtonsoft return <c>string</c>,
    ///         so it diverges the two rather than converging them. Closing that needs a Newtonsoft counterpart
    ///         to that converter. Every <em>declared</em> <c>DateTime</c> member keeps its exact kind and ticks;
    ///         only the undeclared case changes.
    ///     </para>
    ///     <para>
    ///         A <c>JsonConverter</c> cannot substitute for this. By the time <c>ReadJson</c> runs, the reader
    ///         has already turned the token into a <c>DateTime</c> and the original offset is gone.
    ///     </para>
    ///     <para>
    ///         <c>FloatParseHandling.Decimal</c> is load-bearing for the same reason (#5876). The serializer runs
    ///         with <c>MetadataPropertyHandling.ReadAhead</c>, so each object is first buffered as a
    ///         <c>JObject</c>, and the reader's default turns every fractional token into a <c>double</c> there.
    ///         A <c>decimal</c> member was then rebuilt from that double. Up to .NET 10 the double-to-decimal
    ///         conversion rounded to 15 significant digits and hid it for ordinary values; .NET 11 converts the
    ///         exact binary value, so <c>123.45m</c> came back as <c>123.45000000000000284217094304m</c>.
    ///         A <c>double</c> member converts from the decimal token as before; an undeclared
    ///         <c>object</c>/<c>dynamic</c> member now materialises a fractional number as <c>decimal</c>.
    ///     </para>
    /// </remarks>
    private JsonTextReader GetJsonTextReader(Stream stream)
    {
        return new(stream.GetStreamReader())
        {
            ArrayPool = _jsonArrayPool, CloseInput = false, DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Decimal
        };
    }

    /// <inheritdoc cref="GetJsonTextReader(Stream)" />
    private JsonTextReader GetJsonTextReader(TextReader textReader)
    {
        return new(textReader)
        {
            ArrayPool = _jsonArrayPool, CloseInput = false, DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Decimal
        };
    }
}
