using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Linq.Members;
using Marten.Internal;
using Marten.Linq.SqlGeneration;
using Weasel.Core;
using Weasel.Postgresql;

namespace Marten.Schema.Identity;

[UnconditionalSuppressMessage("Trimming", "IL2070",
    Justification = "Class-level: reflects PublicMethods/PublicProperties on a Type whose runtime instance is preserved at the StoreOptions / projection-registration boundary.")]
public class ValueTypeIdGeneration: ValueTypeInfo, IIdGeneration, IStrongTypedIdGeneration
{
    private readonly IScalarSelectClause _selector;

    private ValueTypeIdGeneration(Type outerType, PropertyInfo valueProperty, Type simpleType, ConstructorInfo ctor)
        : base(outerType, simpleType, valueProperty, ctor)
    {
        // #5589: registry first, reflective fallback. CloseAndBuildAs is Activator on a runtime-computed
        // generic, which a Native AOT image cannot produce unless something rooted it.
        _selector = BuildSelectClause(this, RuntimeFeature.IsDynamicCodeSupported);
    }

    private ValueTypeIdGeneration(Type outerType, PropertyInfo valueProperty, Type simpleType, MethodInfo builder)
        : base(outerType, simpleType, valueProperty, builder)
    {
        // #5589: registry first, reflective fallback. CloseAndBuildAs is Activator on a runtime-computed
        // generic, which a Native AOT image cannot produce unless something rooted it.
        _selector = BuildSelectClause(this, RuntimeFeature.IsDynamicCodeSupported);
    }

    /// <summary>
    ///     The registered select clause for this id, or the reflective one when nothing registered it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         #5600. The reflective fallback is <c>Activator.CreateInstance</c> on a generic closed over a
    ///         VALUE type at runtime, which a Native AOT image has no code for. It used to simply be allowed
    ///         to fail, and what reached the user was
    ///         <c>MissingMethodException: No parameterless constructor defined for type
    ///         'ValueTypeIdSelectClause`2[YourId,System.Guid]'</c> — true, and no help at all in working out
    ///         that the fix is one registration call. It also arrives while the FIRST document's mapping is
    ///         built, so it reads like a bootstrap bug rather than a missing opt-in.
    ///     </para>
    ///     <para>
    ///         <paramref name="canEmit" /> is a parameter rather than a direct
    ///         <see cref="RuntimeFeature.IsDynamicCodeSupported" /> read so that a JIT test can exercise the
    ///         AOT branch — the same reason <c>LinqInternalExtensions.CompileValueReader</c> takes one
    ///         (#5328). A guard that can only be reached by publishing natively is a guard nothing checks.
    ///     </para>
    /// </remarks>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    internal static IScalarSelectClause BuildSelectClause(ValueTypeIdGeneration generation, bool canEmit)
    {
        var registered = ValueTypeIdRegistry.TryIdSelectClause(generation.OuterType, generation.SimpleType,
            generation);
        if (registered != null) return registered;

        if (!canEmit)
        {
            throw new InvalidOperationException(
                $"The strong-typed identity {generation.OuterType.FullNameInCode()} has not been registered, and this is a Native AOT image, "
                + $"which has no instantiation of Marten's identity generics closed over it. Add one line per document type that uses it:{Environment.NewLine}{Environment.NewLine}"
                + $"    opts.RegisterValueTypeId<TDocument, {generation.OuterType.NameInCode()}, {generation.SimpleType.NameInCode()}>();{Environment.NewLine}{Environment.NewLine}"
                + "Naming all three types is what roots the generics at compile time. Under a JIT the call does nothing. "
                + "See https://martendb.io/configuration/aot-publishing and https://github.com/JasperFx/marten/issues/5589.");
        }

        return typeof(ValueTypeIdSelectClause<,>).CloseAndBuildAs<IScalarSelectClause>(generation,
            generation.OuterType, generation.SimpleType);
    }

    /// <summary>
    ///     A strong-typed id around an int or a long is assigned from the HiLo sequence, so the store's
    ///     schema needs mt_hilo and mt_get_next_hi for it (#6436).
    /// </summary>
    public bool IsNumeric => SimpleType == typeof(int) || SimpleType == typeof(long);

    public ISelectClause BuildSelectClause(string tableName)
    {
        return _selector.CloneToOtherTable(tableName);
    }

    /// <summary>
    ///     Whether <paramref name="idType" /> has the SHAPE of a strong-typed id, without registering
    ///     anything or constructing anything.
    /// </summary>
    /// <remarks>
    ///     <see cref="IsCandidate" /> cannot be used to ask the question speculatively: it registers the
    ///     type on the global <see cref="PostgresqlProvider" /> singleton and closes an open generic to
    ///     build the select clause. Identity resolution has to test many members to find one, so it asks
    ///     this instead and only lets <see cref="IsCandidate" /> near the member it actually picked
    ///     (#5562).
    /// </remarks>
    public static bool IsCandidateShape(Type idType) => tryMatch(idType, out _, out _, out _, out _);

    public static bool IsCandidate(Type idType, [NotNullWhen(true)]out ValueTypeIdGeneration? idGeneration)
    {
        idGeneration = default;

        if (!tryMatch(idType, out var outerType, out var innerProperty, out var ctor, out var builder))
        {
            return false;
        }

        var identityType = innerProperty.PropertyType;
        var dbType = PostgresqlProvider.Instance.GetDatabaseType(identityType, EnumStorage.AsInteger);
        var parameterType = PostgresqlProvider.Instance.TryGetDbType(identityType);

        PostgresqlProvider.Instance.RegisterMapping(outerType, dbType, parameterType);
        // #6336: an identity's mapping is process-wide, as the id machinery that reads it is
        ValueTypeColumnMappings.MarkProcessWide(outerType);

        idGeneration = ctor != null
            ? new ValueTypeIdGeneration(outerType, innerProperty, identityType, ctor)
            : new ValueTypeIdGeneration(outerType, innerProperty, identityType, builder!);

        return true;
    }

    /// <summary>
    ///     The pure half of <see cref="IsCandidate" />: decides whether the type is a strong-typed id and
    ///     hands back the pieces, touching no global state.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Inspects the public constructors, properties and static builder methods of an id type that a document mapping declares. The document's assembly is rooted per the AOT guide, and an id type whose members were trimmed is not matched, which leaves the id unmapped rather than wrong. RegisterValueTypeId<TDoc, TWrapper, TInner>() names the type statically.")]
    private static bool tryMatch(
        Type idType,
        out Type outerType,
        [NotNullWhen(true)] out PropertyInfo? innerProperty,
        out ConstructorInfo? ctor,
        out MethodInfo? builder)
    {
        outerType = idType;
        innerProperty = null;
        ctor = null;
        builder = null;

        if (idType == typeof(Type)) return false;
        if (idType == typeof(BigInteger)) return false;

        if (idType.IsGenericType && idType.IsNullable())
        {
            idType = idType.GetGenericArguments().Single();
            outerType = idType;
        }

        if (idType.IsClass)
        {
            return false;
        }

        if (!idType.IsPublic && !idType.IsNestedPublic)
        {
            return false;
        }

        // Reject multi-property value objects (e.g. `Money(decimal Amount, Guid CurrencyId)`)
        // before any further matching. Such types' canonical constructors take more than one
        // argument; a strong-typed-id wrapper takes at most one. Without this guard the
        // ValidIdTypes filter below would silently drop the non-id-typed property, see only
        // the Guid one, match a static `Zero(Guid)` builder, and — as a side effect — register
        // the entire value object as a `uuid` column on the global PostgresqlProvider singleton,
        // breaking LINQ resolution for any document that uses it as a property.
        if (idType.GetConstructors().Any(c => c.GetParameters().Length > 1))
        {
            return false;
        }

        var properties = idType.GetProperties()
            .Where(x => DocumentMapping.ValidIdTypes.Contains(x.PropertyType))
            .ToArray();

        if (properties.Length != 1)
        {
            return false;
        }

        var candidate = properties[0];
        var identityType = candidate.PropertyType;

        ctor = idType.GetConstructors().FirstOrDefault(x =>
            x.GetParameters().Length == 1 && x.GetParameters()[0].ParameterType == identityType);

        if (ctor != null)
        {
            innerProperty = candidate;
            return true;
        }

        builder = idType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(x =>
                x.ReturnType == idType && x.GetParameters().Length == 1 &&
                x.GetParameters()[0].ParameterType == identityType);

        if (builder != null)
        {
            innerProperty = candidate;
            return true;
        }

        return false;
    }

    public string ParameterValue(DocumentMapping mapping)
    {
        if (mapping.IdMember.GetRawMemberType()!.IsNullable())
        {
            return $"{mapping.IdMember.Name}.Value.{ValueProperty.Name}";
        }

        return $"{mapping.IdMember.Name}.{ValueProperty.Name}";
    }

    public Func<object, T> BuildInnerValueSource<T>()
    {
        // #5579: emits where the platform allows it, reflects where it does not. See
        // StrongTypedIdValueSource -- the JasperFx 2.80 wrapper fix did not cover this half.
        return StrongTypedIdValueSource.Build<T>(OuterType, ValueProperty);
    }
}

public class ValueTypeIdSelectClause<TOuter, TInner>: ValueTypeSelectClause<TOuter, TInner> where TOuter : struct
{
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public ValueTypeIdSelectClause(ValueTypeIdGeneration idGeneration): base(
        "d.id",
        idGeneration.CreateWrapper<TOuter, TInner>()
    )
    {
    }
}
