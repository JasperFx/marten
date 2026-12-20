#nullable enable
using System.Diagnostics.CodeAnalysis;
using System;
using System.Linq;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Internal;
using Marten.Internal.Storage;
using Marten.Schema;
using Marten.Schema.Identity;
using Marten.Schema.Identity.Sequences;

using Weasel.Core.Identity;
using Marten.Util;

namespace Marten.Internal.ClosedShape;

/// <summary>
/// W3 spike: hook for registering a hand-written closed-shape
/// <see cref="DocumentStorage{T, TId}"/> with a live <see cref="DocumentStore"/>
/// instance. Bypasses <c>ProviderGraph</c>'s codegen-emit path for the
/// registered document type.
/// </summary>
/// <remarks>
/// Must be called <strong>before</strong> any session that touches
/// <typeparamref name="TDoc"/> is opened — <c>ProviderGraph.StorageFor&lt;T&gt;</c>
/// memoizes the provider on first access, and we need our pre-built one
/// to land first.
/// </remarks>
public static class ClosedShapeRegistration
{
    /// <summary>
    /// Register the closed-shape document storage for a <typeparamref name="TDoc"/>
    /// with a <see cref="Guid"/> id (uses sequential-GUID identity strategy
    /// — equivalent to Marten's default <c>SequentialGuidIdGeneration</c>).
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "LambdaBuilder's accessors (and the Weasel identification types built on them) use FastExpressionCompiler only when dynamic code is supported; under Native AOT they take a reflective fallback, which JasperFx marks as trim-safe and the RUC warning as conservative. The member comes from the document mapping, found by reflecting over a document type the AOT guide roots (TrimmerRootAssembly).")]
    public static void UseLightweightSequentialGuidClosedShape<TDoc>(this IDocumentStore store)
        where TDoc : class
    {
        var documentStore = (DocumentStore)store;
        var options = documentStore.Options;
        var mapping = options.Storage.FindMapping(typeof(TDoc)).As<DocumentMapping>();

        if (mapping.IdType != typeof(Guid))
        {
            throw new InvalidOperationException(
                $"{typeof(TDoc).Name} must use a Guid id to register with sequential-GUID identity — found {mapping.IdType.Name}.");
        }

        var identification = new SequentialGuidIdentification<TDoc>(mapping.IdMember, SequentialGuid.PostgresOrder);
        RegisterClosedShape<TDoc, Guid>(documentStore, mapping, identification);
    }

    /// <summary>
    /// Register the closed-shape document storage for a <typeparamref name="TDoc"/>
    /// with a <see cref="string"/> id, using externally-assigned keys
    /// (callers set the id themselves; the strategy refuses to auto-generate).
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "LambdaBuilder's accessors (and the Weasel identification types built on them) use FastExpressionCompiler only when dynamic code is supported; under Native AOT they take a reflective fallback, which JasperFx marks as trim-safe and the RUC warning as conservative. The member comes from the document mapping, found by reflecting over a document type the AOT guide roots (TrimmerRootAssembly).")]
    public static void UseExternallyAssignedStringClosedShape<TDoc>(this IDocumentStore store)
        where TDoc : class
    {
        var documentStore = (DocumentStore)store;
        var options = documentStore.Options;
        var mapping = options.Storage.FindMapping(typeof(TDoc)).As<DocumentMapping>();

        if (mapping.IdType != typeof(string))
        {
            throw new InvalidOperationException(
                $"{typeof(TDoc).Name} must use a string id for externally-assigned identity — found {mapping.IdType.Name}.");
        }

        var identification = new StringIdentification<TDoc>(mapping.IdMember);
        RegisterClosedShape<TDoc, string>(documentStore, mapping, identification);
    }

    /// <summary>
    /// Shared registration plumbing: builds the descriptor + 4 storage
    /// instances (one per StorageStyle) and appends them as a
    /// <see cref="DocumentProvider{T}"/> to the live ProviderGraph.
    /// </summary>
    private static void RegisterClosedShape<TDoc, TId>(
        DocumentStore documentStore,
        DocumentMapping mapping,
        IIdentification<TDoc, TId> identification)
        where TDoc : class
        where TId : notnull
    {
        var provider = BuildProvider<TDoc, TId>(mapping, identification);
        ((ProviderGraph)documentStore.Options.Providers).Append(provider);
    }

    /// <summary>
    /// Build a closed-shape <see cref="DocumentProvider{TDoc}"/> for any
    /// supported document mapping — the only document-storage path now
    /// that the Roslyn-emit codegen has been retired (#4404).
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "LambdaBuilder's accessors (and the Weasel identification types built on them) use FastExpressionCompiler only when dynamic code is supported; under Native AOT they take a reflective fallback, which JasperFx marks as trim-safe and the RUC warning as conservative. The member comes from the document mapping, found by reflecting over a document type the AOT guide roots (TrimmerRootAssembly).")]
    internal static DocumentProvider<TDoc> BuildSupportedProvider<TDoc>(DocumentMapping mapping)
        where TDoc : notnull
    {
        // Both ValueTypeIdGeneration (Vogen / StronglyTypedId) and
        // FSharpDiscriminatedUnionIdGeneration (F# single-case DU)
        // extend ValueTypeInfo and share the same shape (OuterType /
        // SimpleType / ValueProperty / Ctor|Builder). The closed-shape
        // identification only needs the base shape, so dispatch them
        // through the same provider builder.
        if (mapping.IdStrategy is ValueTypeInfo vt)
        {
            return BuildValueTypeProvider<TDoc>(mapping, vt);
        }

        if (mapping.IdType == typeof(Guid))
        {
            IIdentification<TDoc, Guid> identification = mapping.IdStrategy is GuidIdGeneration
                ? new GuidIdentification<TDoc>(mapping.IdMember)
                : new SequentialGuidIdentification<TDoc>(mapping.IdMember, SequentialGuid.PostgresOrder);
            return BuildProvider<TDoc, Guid>(mapping, identification);
        }

        if (mapping.IdType == typeof(string))
        {
            IIdentification<TDoc, string> identification = mapping.IdStrategy is IdentityKeyGeneration
                ? new IdentityKeyIdentification<TDoc>(mapping.IdMember, mapping.Alias, mapping.DocumentType)
                : new StringIdentification<TDoc>(mapping.IdMember);
            return BuildProvider<TDoc, string>(mapping, identification);
        }

        if (mapping.IdType == typeof(int))
        {
            var identification = new HiloIntIdentification<TDoc>(mapping.IdMember, mapping.DocumentType);
            return BuildProvider<TDoc, int>(mapping, identification);
        }

        if (mapping.IdType == typeof(long))
        {
            var identification = new HiloLongIdentification<TDoc>(mapping.IdMember, mapping.DocumentType);
            return BuildProvider<TDoc, long>(mapping, identification);
        }

        // #6341: a DateOnly id is always assigned; nothing generates one, and default(DateOnly) is refused
        if (mapping.IdType == typeof(DateOnly))
        {
            var identification = new DateOnlyIdentification<TDoc>(mapping.IdMember);
            return BuildProvider<TDoc, DateOnly>(mapping, identification);
        }

        // Use InvalidDocumentException so the live-aggregation path in
        // QuerySession.TryGetStorageForLiveAggregation can catch it and
        // register the type as identity-less (the codegen path threw
        // the same kind for aggregates with no Id member).
        throw new Marten.Exceptions.InvalidDocumentException(
            $"No closed-shape id strategy is registered for {typeof(TDoc).FullName} (id type {mapping.IdType?.FullName}, strategy {mapping.IdStrategy?.GetType().FullName}).");
    }

    /// <summary>
    /// W3 spike (M15): build a closed-shape provider for a strong-typed
    /// id whose wrapper type isn't known at compile time. Constructs the
    /// per-wrapper <see cref="ValueTypeIdentification{TDoc, TWrapper, TInner}"/>
    /// via <c>CloseAndBuildAs</c> and hands the closed-shape descriptor
    /// the wrapper type as TId. Accepts the <see cref="ValueTypeInfo"/>
    /// base so both Vogen / StronglyTypedId
    /// (<c>ValueTypeIdGeneration</c>) and F# discriminated-union
    /// (<c>FSharpDiscriminatedUnionIdGeneration</c>) id strategies
    /// flow through here.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Reached only on a ValueTypeIdRegistry miss, i.e. a strong-typed id that was never registered. RegisterValueTypeId<TDoc, TWrapper, TInner>() roots these instantiations statically, and the AOT guide requires it for every strong-typed id; under a JIT the reflective tail is correct.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Reached only on a ValueTypeIdRegistry miss, i.e. a strong-typed id that was never registered. RegisterValueTypeId<TDoc, TWrapper, TInner>() roots these instantiations statically, and the AOT guide requires it for every strong-typed id; under a JIT the reflective tail is correct.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "BuildProvider<TDoc, TId> and ValueTypeIdentification<,,> put no DynamicallyAccessedMembers requirements on their type arguments, so closing them cannot lose members. The AOT side of this call is covered by the IL3050 justification.")]
    private static DocumentProvider<TDoc> BuildValueTypeProvider<TDoc>(DocumentMapping mapping, ValueTypeInfo vt)
        where TDoc : notnull
    {
        var wrapperType = vt.OuterType;
        var innerType = vt.SimpleType;

        // #5589: registry first. The reflective tail below closes ValueTypeIdentification<,,> AND
        // BuildProvider<TDoc,TWrapper>, and the latter being a runtime METHOD instantiation means every
        // storage type it constructs is one too -- about eight of them. One registered delegate roots the
        // whole subtree because the compiler closes BuildProviderFor<TDoc,TWrapper> inside it.
        var registered = ValueTypeIdRegistry.TryProvider<TDoc>(wrapperType, mapping, vt);
        if (registered != null) return registered;

        var identification = typeof(ValueTypeIdentification<,,>)
            .CloseAndBuildAs<object>(
                mapping.IdMember, vt, (object)mapping.DocumentType,
                typeof(TDoc), wrapperType, innerType);

        var buildProvider = typeof(ClosedShapeRegistration)
            .RequireMethod(nameof(BuildProvider), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .MakeGenericMethod(typeof(TDoc), wrapperType);

        return (DocumentProvider<TDoc>)buildProvider.Invoke(null, new object?[] { mapping, identification })!;
    }

    /// <summary>
    ///     #5589: the statically-closed entry point the registry's delegates call, so the storage subtree is
    ///     rooted at compile time rather than produced by MakeGenericMethod.
    /// </summary>
    internal static DocumentProvider<TDoc> BuildProviderFor<TDoc, TId>(DocumentMapping mapping,
        IIdentification<TDoc, TId> identification)
        where TDoc : notnull
        where TId : notnull
        => BuildProvider<TDoc, TId>(mapping, identification);

    private static DocumentProvider<TDoc> BuildProvider<TDoc, TId>(
        DocumentMapping mapping,
        IIdentification<TDoc, TId> identification)
        where TDoc : notnull
        where TId : notnull
    {
        var descriptor = DocumentStorageDescriptorBuilder.Build<TDoc, TId>(mapping, identification);

        // #5733: the four tracking modes are Weasel's closed-shape bases (weasel#811), each carrying
        // Marten's rules and LINQ facet. The write operations and selectors come from the bases for the
        // descriptor's concurrency mode, so there is one storage per tracking mode rather than one per
        // (tracking mode, concurrency mode) pair.
        var rules = new MartenClosedShapeStorageRules<TDoc, TId>(mapping);

        var queryOnly = new QueryOnlyClosedShapeStorage<TDoc, TId>(descriptor, rules);
        var lightweight = new LightweightClosedShapeStorage<TDoc, TId>(descriptor, rules);
        var identityMap = new IdentityMapClosedShapeStorage<TDoc, TId>(descriptor, rules);
        var dirtyTracking = new DirtyCheckedClosedShapeStorage<TDoc, TId>(descriptor, rules);

        var bulkLoader = new ClosedShapeBulkLoader<TDoc, TId>(lightweight, descriptor, mapping);
        return new MartenDocumentProvider<TDoc>(
            bulkLoader,
            queryOnly: queryOnly,
            lightweight: lightweight,
            identityMap: identityMap,
            dirtyTracking: dirtyTracking);
    }
}
