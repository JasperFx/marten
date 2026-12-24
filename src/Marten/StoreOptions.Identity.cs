using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Internal.Storage;
using Marten.Schema.Identity;
using Marten.Schema.Identity.Sequences;
using Weasel.Core;
using Weasel.Postgresql;
using System.Diagnostics.CodeAnalysis;

namespace Marten;

[UnconditionalSuppressMessage("Trimming", "IL2070",
    Justification = "Class-level: reflects PublicMethods/PublicProperties on a Type whose runtime instance is preserved at the StoreOptions / projection-registration boundary.")]
public partial class StoreOptions
{
    internal IDocumentStorage<TDoc, TId> ResolveCorrectedDocumentStorage<TDoc, TId>(DocumentTracking tracking) where TDoc : notnull where TId : notnull
        => ResolveCorrectedDocumentStorage<TDoc, TId>(Providers, tracking);

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    internal IDocumentStorage<TDoc, TId> ResolveCorrectedDocumentStorage<TDoc, TId>(IProviderGraph providers, DocumentTracking tracking) where TDoc : notnull where TId : notnull
    {
        var provider = providers.StorageFor<TDoc>();
        var raw = provider.Select(tracking);

        if (raw is IDocumentStorage<TDoc, TId> storage) return storage;

        var valueTypeInfo = TryFindValueType(raw.IdType);
        if (valueTypeInfo == null)
            throw new InvalidOperationException(
                $"Invalid identifier type for aggregate {typeof(TDoc).FullNameInCode()}. Id type is {raw.IdType.FullNameInCode()}");

        return typeof(ValueTypeIdentifiedDocumentStorage<,,>).CloseAndBuildAs<IDocumentStorage<TDoc, TId>>(
            valueTypeInfo, raw, typeof(TDoc), typeof(TId),
            raw.IdType);
    }


    internal IIdGeneration DetermineIdStrategy(Type documentType, MemberInfo idMember)
    {
        var idType = idMember.GetMemberType()!;

        if (!idMemberIsSettable(idMember) && !FSharpDiscriminatedUnionIdGeneration.IsFSharpSingleCaseDiscriminatedUnion(idType))
        {
            return new NoOpIdGeneration();
        }

        if (idType == typeof(string))
        {
            return new StringIdGeneration();
        }

        if (idType == typeof(Guid))
        {
            return new SequentialGuidIdGeneration();
        }

        if (idType == typeof(int) || idType == typeof(long))
        {
            return new HiloIdGeneration(documentType, Advanced.HiloSequenceDefaults);
        }

        // #6341: assigned, like a string id; the closed-shape provider refuses default(DateOnly)
        if (idType == typeof(DateOnly))
        {
            return new DateOnlyIdGeneration();
        }

        // Each document keeps its own id generation; the registry keeps whichever entry for the id type
        // arrived first (#6288), which is the one lookups always returned.
        if (ValueTypeIdGeneration.IsCandidate(idType, out var valueTypeIdGeneration))
        {
            addValueType(valueTypeIdGeneration);
            return valueTypeIdGeneration;
        }

        if (FSharpDiscriminatedUnionIdGeneration.IsCandidate(idType, out var fSharpDiscriminatedUnionIdGeneration))
        {
            addValueType(fSharpDiscriminatedUnionIdGeneration);
            return fSharpDiscriminatedUnionIdGeneration;
        }

        throw new ArgumentOutOfRangeException(nameof(documentType),
            $"Marten cannot use the type {idType.FullName} as the Id for a persisted document. Use int, long, Guid, string or DateOnly");
    }

    private bool idMemberIsSettable(MemberInfo idMember)
    {
        if (idMember is FieldInfo f) return f.IsPublic;
        if (idMember is PropertyInfo p) return p.CanWrite && p.SetMethod != null;

        return false;
    }

    internal ValueTypeInfo? TryFindValueType(Type idType)
    {
        return Volatile.Read(ref _valueTypesByOuterType).TryFind(idType, out var valueType) ? valueType : null;
    }

    internal ValueTypeInfo FindOrCreateValueType(Type idType)
    {
        // Two threads can both miss here and both register; addValueType keeps the first and hands
        // the second thread that same entry back.
        return TryFindValueType(idType) ?? RegisterValueType(idType);
    }

    /// <summary>
    /// Register a custom value type with Marten. Doing this enables Marten
    /// to use this type correctly within LINQ expressions. The "TValueType"
    /// should wrap a single, primitive value with a single public get-able
    /// property
    /// </summary>
    /// <param name="type"></param>
    /// <returns></returns>
    public ValueTypeInfo RegisterValueType<TValueType>() where TValueType : notnull
    {
        return RegisterValueType(typeof(TValueType));
    }

    /// <summary>
    /// Register a custom value type with Marten. Doing this enables Marten
    /// to use this type correctly within LINQ expressions. The "value type"
    /// should wrap a single, primitive value with a single public get-able
    /// property
    /// </summary>
    /// <param name="type"></param>
    /// <returns></returns>
    public ValueTypeInfo RegisterValueType(Type type)
    {
        PropertyInfo? valueProperty;
        if (FSharpDiscriminatedUnionIdGeneration.IsFSharpSingleCaseDiscriminatedUnion(type))
        {
            valueProperty = type.GetProperties().Where(x => x.Name != "Tag").SingleOrDefaultIfMany();
        }
        else if (FSharpTypeHelper.IsFSharpOptionType(type))
        {
            var innerType = type.GetGenericArguments().Single();
            valueProperty = type.GetProperty("Value");
            var optionBuilder = type.GetMethod("Some", BindingFlags.Static | BindingFlags.Public);
            var valueType = new ValueTypeInfo(type, innerType, valueProperty, optionBuilder);
            return addValueType(valueType);
        }
        else
        {
            valueProperty = type.GetProperties().SingleOrDefaultIfMany();
        }

        if (valueProperty == null || !valueProperty.CanRead) throw new InvalidValueTypeException(type, "Must be only a single public, 'gettable' property");

        var ctor = type.GetConstructors()
            .FirstOrDefault(x => x.GetParameters().Length == 1 && x.GetParameters()[0].ParameterType == valueProperty.PropertyType);

        if (ctor != null)
        {
            var valueType = new ValueTypeInfo(type, valueProperty.PropertyType, valueProperty, ctor);
            registerValueTypeMapping(valueType);
            return addValueType(valueType);
        }

        var candidateBuilders = type.GetMethods(BindingFlags.Static | BindingFlags.Public).Where(x =>
        {
            var parameters = x.GetParameters();
            return parameters.Length == 1 && parameters[0].ParameterType == valueProperty.PropertyType;
        }).ToArray();

        var builder = candidateBuilders.FirstOrDefault(x => x.ReturnType == type)
                      ?? candidateBuilders.FirstOrDefault();

        if (builder != null)
        {
            var valueType = new ValueTypeInfo(type, valueProperty.PropertyType, valueProperty, builder);
            registerValueTypeMapping(valueType);
            return addValueType(valueType);
        }

        throw new InvalidValueTypeException(type,
            "Unable to determine either a builder static method or a constructor to use");
    }

    /// <summary>
    ///     Teach the Postgres provider how a value type's column is typed, so a duplicated field or a
    ///     parameter built from it can infer an NpgsqlDbType.
    /// </summary>
    /// <remarks>
    ///     #5562. This used to happen only as a SIDE EFFECT of the strong-typed-id probe, which ran over
    ///     every property and field of every mapped type and registered anything shaped like a
    ///     strong-typed id. A value type registered here and used as a duplicated field rather than as an
    ///     id therefore worked only because some document happened to carry it where the probe reached
    ///     it. Narrowing that probe to the chosen id member would have taken this with it, so the
    ///     registration now belongs to the call that registers the value type -- which is where a reader
    ///     would look for it anyway.
    ///
    ///     F# option types are deliberately excluded, as they were before: neither probe ever accepted
    ///     one (ValueTypeIdGeneration rejects classes, and the DU probe requires a name ending in "Id"),
    ///     so registering them here would be a new behaviour rather than a preserved one.
    ///
    ///     #6336: the provider is one singleton per process, so the mapping is recorded in
    ///     <see cref="ValueTypeColumnMappings" /> as well, and a store that has not registered the type
    ///     itself does not see it (<see cref="HasTypeMapping" />, <see cref="GetDatabaseType" />).
    /// </remarks>
    private static void registerValueTypeMapping(ValueTypeInfo valueType)
    {
        var dbType = PostgresqlProvider.Instance.GetDatabaseType(valueType.SimpleType, EnumStorage.AsInteger);
        var parameterType = PostgresqlProvider.Instance.TryGetDbType(valueType.SimpleType);

        ValueTypeColumnMappings.RegisterForValueType(valueType.OuterType, dbType, parameterType);
    }

    /// <summary>
    ///     #6336: does this store map <paramref name="type" /> to a scalar column type? The same as
    ///     <c>PostgresqlProvider.Instance.HasTypeMapping()</c>, except that a mapping another store added by
    ///     registering a value type is not seen by a store that has not registered that type itself.
    /// </summary>
    internal bool HasTypeMapping(Type type)
    {
        return PostgresqlProvider.Instance.HasTypeMapping(type) && !isValueTypeRegisteredOnlyElsewhere(type);
    }

    /// <summary>
    ///     #6336: the Postgres column type of <paramref name="type" /> in this store. The same as
    ///     <c>PostgresqlProvider.Instance.GetDatabaseType()</c>, except that a value type another store
    ///     registered, and this one did not, is <c>jsonb</c> here, as it is in a process where no store
    ///     registered it.
    /// </summary>
    internal string GetDatabaseType(Type type, EnumStorage enumStorage)
    {
        return isValueTypeRegisteredOnlyElsewhere(type)
            ? "jsonb"
            : PostgresqlProvider.Instance.GetDatabaseType(type, enumStorage);
    }

    private bool isValueTypeRegisteredOnlyElsewhere(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return ValueTypeColumnMappings.IsPerStore(underlying) && TryFindValueType(underlying) == null;
    }

    public void RegisterFSharpOptionValueTypes()
    {
        if (!FSharpTypeHelper.IsFSharpCoreAvailable) return;

        var innerTypes = new[]
        {
            typeof(Guid), typeof(string), typeof(long), typeof(int), typeof(bool),
            typeof(decimal), typeof(char), typeof(double), typeof(float),
            typeof(uint), typeof(ulong), typeof(short), typeof(ushort),
            typeof(DateTime), typeof(DateTimeOffset)
        };

        foreach (var inner in innerTypes)
        {
            var optionType = FSharpTypeHelper.MakeFSharpOptionType(inner);
            if (optionType != null) RegisterValueType(optionType);
        }
    }

    private readonly Lock _valueTypesLock = new();
    private ValueTypeInfo[] _valueTypes = [];
    private ImHashMap<Type, ValueTypeInfo> _valueTypesByOuterType = ImHashMap<Type, ValueTypeInfo>.Empty;

    /// <summary>
    ///     The registered value types in registration order, as a snapshot that never changes once it has
    ///     been handed out. There is at most one entry per <see cref="ValueTypeInfo.OuterType" />.
    /// </summary>
    /// <remarks>
    ///     Document mappings are built lazily, on whichever thread first asks for the type, and building
    ///     one with a strong-typed id registers that id here. So this is written at runtime from several
    ///     threads while LINQ parsing reads it. Every write replaces the array instead of changing it,
    ///     which lets a reader enumerate without a lock. As a <c>List&lt;T&gt;</c>, two concurrent adds
    ///     could leave a null element behind, and from then on every member lookup threw (#6284).
    ///     Look a single type up with <see cref="TryFindValueType" />, not by walking this.
    /// </remarks>
    internal IReadOnlyList<ValueTypeInfo> ValueTypes => Volatile.Read(ref _valueTypes);

    /// <summary>
    ///     Register a value type unless one for the same <see cref="ValueTypeInfo.OuterType" /> already
    ///     is, and return whichever entry is registered.
    /// </summary>
    /// <remarks>
    ///     #6288. Every document keyed by the same strong-typed id registers that id while its mapping is
    ///     built, and <see cref="FindOrCreateValueType" /> checks and then registers, so the same wrapper
    ///     type arrives here many times, sometimes from several threads at once. The first registration
    ///     wins: readers always took the first match, so keeping only that one changes no lookup.
    ///
    ///     #6289. The map keyed by <see cref="ValueTypeInfo.OuterType" /> serves the lookups lock-free;
    ///     the array keeps the registration order for anything that walks the whole set. The array is
    ///     published first, so a type a reader can find is always in the array too.
    /// </remarks>
    private ValueTypeInfo addValueType(ValueTypeInfo valueType)
    {
        lock (_valueTypesLock)
        {
            if (_valueTypesByOuterType.TryFind(valueType.OuterType, out var existing))
            {
                return existing;
            }

            Volatile.Write(ref _valueTypes, [.._valueTypes, valueType]);
            Volatile.Write(ref _valueTypesByOuterType, _valueTypesByOuterType.AddOrUpdate(valueType.OuterType, valueType));

            return valueType;
        }
    }
}
