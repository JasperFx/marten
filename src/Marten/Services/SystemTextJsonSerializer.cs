#nullable enable
using System;
using System.Buffers;
using System.Data.Common;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Services.Json;
using Marten.Util;
using Npgsql;
using NpgsqlTypes;
using Weasel.Core;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Services;

/// <summary>
///     Serializer based on System.Text.Json
/// </summary>
public class SystemTextJsonSerializer: ISerializer
{
    private readonly JsonSerializerOptions _clean;
    private readonly JsonSerializerOptions _options;
    private readonly JsonSerializerOptions _optionsDeserialize;
    private readonly JsonSerializerOptions _withTypes;

    private Casing _casing = Casing.Default;
    private EnumStorage _enumStorage = EnumStorage.AsInteger;

    private JsonDocumentOptions _optionsJsonDocumentDeserialize;

    public SystemTextJsonSerializer()
        : this(null)
    {
    }

    public SystemTextJsonSerializer(JsonSerializerOptions? options)
    {
        options ??= new();
        _clean = new(options);
        _options = new(options);
        _optionsDeserialize = new(options);
        _withTypes = new(options);

        _optionsDeserialize.Converters.Add(new SystemObjectNewtonsoftCompatibleConverter());

        _optionsDeserialize.PropertyNamingPolicy =
            _options.PropertyNamingPolicy
                = _clean.PropertyNamingPolicy
                    = _withTypes.PropertyNamingPolicy = null;

        _optionsDeserialize.EnableDynamicTypes();
        _options.EnableDynamicTypes();
        _clean.EnableDynamicTypes();
        _withTypes.EnableDynamicTypes();

        // #5812: on by default since 10.0, so polymorphic JSON reads when "$type" is not the first property
        // (PostgreSQL's jsonb does not keep property order). Set it back with Configure() or
        // StoreOptions.RestoreV9Defaults().
        _optionsDeserialize.AllowOutOfOrderMetadataProperties =
            _options.AllowOutOfOrderMetadataProperties =
                _clean.AllowOutOfOrderMetadataProperties =
                    _withTypes.AllowOutOfOrderMetadataProperties = true;

        excludeBinaryData();
        syncDocumentDeserializeOptions();
    }

    /// <summary>
    ///     #5735: the options documents are written with, after casing and enum storage are applied. LINQ
    ///     reads a union member's case shapes from these; never mutate them.
    /// </summary>
    internal JsonSerializerOptions WriteOptions => _options;

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public string ToJson(object? document)
    {
        if (document is null)
        {
            // Cannot call "GetType()" on null, so mimic Newtonsoft.Json behaviour
            return "null";
        }

        return JsonSerializer.Serialize(document, document.GetType(), _options);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public void WriteTo(IBufferWriter<byte> writer, object? value)
    {
        if (writer is null) throw new ArgumentNullException(nameof(writer));

        using var jsonWriter = new Utf8JsonWriter(writer);
        if (value is null)
        {
            jsonWriter.WriteNullValue();
        }
        else
        {
            JsonSerializer.Serialize(jsonWriter, value, value.GetType(), _options);
        }
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public void WriteToParameter(NpgsqlParameter parameter, object? value)
    {
        if (parameter is null) throw new ArgumentNullException(nameof(parameter));

        parameter.NpgsqlDbType = NpgsqlDbType.Jsonb;
        if (value is null)
        {
            parameter.Value = DBNull.Value;
            return;
        }

        // SerializeToUtf8Bytes does the same thing the JSON-string round-trip would do
        // but without the UTF-16 string allocation. Allocates one sized byte[] whose
        // lifetime is owned by the Npgsql parameter — safe to keep past method scope.
        parameter.Value = JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), _options);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public T FromJson<T>(Stream stream)
    {
        using var buffer = SharedBuffer.RentAndCopy(stream.ToSOHSkippingStream());
        try
        {
            return JsonSerializer.Deserialize<T>(buffer, _optionsDeserialize);
        }
        catch (NotSupportedException e) when (AnonymousProjection<T>.Yes)
        {
            throw AnonymousProjection<T>.Explain(_optionsDeserialize, e);
        }
    }

    public T FromJson<T>(DbDataReader reader, int index)
    {
        return FromJson<T>(reader.GetStream(index));
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public async ValueTask<T> FromJsonAsync<T>(Stream stream, CancellationToken cancellationToken = default)
    {
        try
        {
            return await JsonSerializer
                .DeserializeAsync<T>(stream.ToSOHSkippingStream(), _optionsDeserialize, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (NotSupportedException e) when (AnonymousProjection<T>.Yes)
        {
            throw AnonymousProjection<T>.Explain(_optionsDeserialize, e);
        }
    }

    public async ValueTask<T> FromJsonAsync<T>(DbDataReader reader, int index,
        CancellationToken cancellationToken = default)
    {
        await using var stream = await reader.GetFieldValueAsync<Stream>(index, cancellationToken)
            .ConfigureAwait(false);
        return await FromJsonAsync<T>(stream, cancellationToken).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public object FromJson(Type type, Stream stream)
    {
        using var buffer = SharedBuffer.RentAndCopy(stream.ToSOHSkippingStream());
        return JsonSerializer.Deserialize(buffer, type, _optionsDeserialize);
    }

    public object FromJson(Type type, DbDataReader reader, int index)
    {
        return FromJson(type, reader.GetFieldValue<Stream>(index));
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public async ValueTask<object> FromJsonAsync(Type type, Stream stream,
        CancellationToken cancellationToken = default)
    {
        return await JsonSerializer
            .DeserializeAsync(stream.ToSOHSkippingStream(), type, _optionsDeserialize, cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<object> FromJsonAsync(Type type, DbDataReader reader, int index,
        CancellationToken cancellationToken = default)
    {
        await using var stream = await reader.GetFieldValueAsync<Stream>(index, cancellationToken)
            .ConfigureAwait(false);
        return await FromJsonAsync(type, stream, cancellationToken).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public string ToCleanJson(object? document)
    {
        return JsonSerializer.Serialize(document, _clean);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public void WriteToCleanJson(IBufferWriter<byte> writer, object? value)
    {
        if (writer is null) throw new ArgumentNullException(nameof(writer));

        using var jsonWriter = new Utf8JsonWriter(writer);
        if (value is null)
        {
            jsonWriter.WriteNullValue();
        }
        else
        {
            JsonSerializer.Serialize(jsonWriter, value, value.GetType(), _clean);
        }
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public string ToJsonWithTypes(object document)
    {
        return JsonSerializer.Serialize(document, _withTypes);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public void WriteToJsonWithTypes(IBufferWriter<byte> writer, object value)
    {
        if (writer is null) throw new ArgumentNullException(nameof(writer));
        if (value is null) throw new ArgumentNullException(nameof(value));

        using var jsonWriter = new Utf8JsonWriter(writer);
        JsonSerializer.Serialize(jsonWriter, value, value.GetType(), _withTypes);
    }

    public ValueCasting ValueCasting => ValueCasting.Strict;

    /// <inheritdoc />
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    public EnumStorage EnumStorage
    {
        get => _enumStorage;
        set
        {
            _enumStorage = value;

            var jsonNamingPolicy = _casing switch
            {
                Casing.CamelCase => JsonNamingPolicy.CamelCase,
                Casing.SnakeCase => JsonNamingPolicy.SnakeCaseLower,
                _ => null
            };

            _optionsDeserialize.PropertyNamingPolicy =
                _options.PropertyNamingPolicy
                    = _clean.PropertyNamingPolicy
                        = _withTypes.PropertyNamingPolicy = jsonNamingPolicy;

            _options.Converters.RemoveAll(x => x is JsonStringEnumConverter);
            _optionsDeserialize.Converters.RemoveAll(x => x is JsonStringEnumConverter);
            _clean.Converters.RemoveAll(x => x is JsonStringEnumConverter);
            _withTypes.Converters.RemoveAll(x => x is JsonStringEnumConverter);

            if (_enumStorage == EnumStorage.AsString)
            {
                var converter = new JsonStringEnumConverter();
                _options.Converters.Add(converter);
                _optionsDeserialize.Converters.Add(converter);
                _clean.Converters.Add(converter);
                _withTypes.Converters.Add(converter);
            }

            var bigIntegerConverter = new SystemTextJsonBigIntegerConverter();
            _options.Converters.Add(bigIntegerConverter);
            _optionsDeserialize.Converters.Add(bigIntegerConverter);
            _clean.Converters.Add(bigIntegerConverter);
            _withTypes.Converters.Add(bigIntegerConverter);
        }
    }

    /// <inheritdoc />
    public Casing Casing
    {
        get => _casing;
        set
        {
            _casing = value;
            // ensure we refresh
            EnumStorage = _enumStorage;
        }
    }

    /// <summary>
    ///  Configure the <see cref="JsonSerializerOptions"/> of the System.Text.Json serializer.
    /// </summary>
    /// <param name="configure"></param>
    public void Configure(Action<JsonSerializerOptions> configure)
    {
        configure(_clean);
        configure(_options);
        configure(_optionsDeserialize);
        configure(_withTypes);

        // #6351: a configure action that replaced the resolver would otherwise put IBinaryDocument.BinaryData
        // back into the JSON
        excludeBinaryData();
        syncDocumentDeserializeOptions();
    }

    /// <summary>
    ///     Opt in to System.Text.Json source generation by layering a
    ///     <see cref="JsonSerializerContext"/> (or any <see cref="IJsonTypeInfoResolver"/>)
    ///     ahead of a reflection-based resolver in every internal
    ///     <see cref="JsonSerializerOptions"/>. Types known to the resolver use its
    ///     precompiled metadata — removing the first-serialize reflection cost and enabling
    ///     AOT-clean serialization for those types — while everything else (Marten's
    ///     dynamic types, internal documents, anything the context doesn't cover) falls back
    ///     to reflection. See marten#4540.
    /// </summary>
    /// <param name="resolver">
    ///     The source-generated <see cref="JsonSerializerContext"/> (e.g. <c>MyContext.Default</c>)
    ///     or any custom <see cref="IJsonTypeInfoResolver"/> to consult first.
    /// </param>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public void UseTypeInfoResolver(IJsonTypeInfoResolver resolver)
    {
        if (resolver is null) throw new ArgumentNullException(nameof(resolver));

        Configure(o =>
            o.TypeInfoResolver = JsonTypeInfoResolver.Combine(
                resolver,
                o.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()));
    }

    /// <summary>
    ///     #6351: leave IBinaryDocument.BinaryData out of the JSON in every set of options; the bytes are stored
    ///     in the mt_binary column.
    /// </summary>
    private void excludeBinaryData()
    {
        excludeBinaryData(_clean);
        excludeBinaryData(_options);
        excludeBinaryData(_optionsDeserialize);
        excludeBinaryData(_withTypes);
    }

    private static void excludeBinaryData(JsonSerializerOptions options)
    {
        var wrapped = BinaryDocumentTypeInfoResolver.Wrap(options.TypeInfoResolver);

        // Assign only on a change: options that have already been used are read-only, and a Configure() call
        // that left the resolver alone must not start throwing because of this
        if (!ReferenceEquals(wrapped, options.TypeInfoResolver))
        {
            options.TypeInfoResolver = wrapped;
        }
    }

    private void syncDocumentDeserializeOptions()
    {
        _optionsJsonDocumentDeserialize = new JsonDocumentOptions
        {
            CommentHandling = _optionsDeserialize.ReadCommentHandling,
            MaxDepth = _optionsDeserialize.MaxDepth,
            AllowTrailingCommas = _optionsDeserialize.AllowTrailingCommas
        };
    }

    public JsonDocument JsonDocumentFromJson(Stream stream)
    {
        using var buffer = SharedBuffer.RentAndCopy(stream.ToSOHSkippingStream());
        return JsonDocument.Parse(buffer, _optionsJsonDocumentDeserialize);
    }

    public JsonDocument JsonDocumentFromJson(DbDataReader reader, int index)
    {
        return JsonDocumentFromJson(reader.GetFieldValue<Stream>(index));
    }
}
