#nullable enable
using System;
using System.Linq;
using ImTools;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Exceptions;
using Marten.Internal.CodeGeneration;
using Marten.Internal.Storage;
using Marten.Schema;
using Marten.Internal.ClosedShape;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Internal;

public class ProviderGraph: IProviderGraph
{
    private readonly StoreOptions _options;
    private readonly System.Threading.Lock _storageLock = new();
    private ImHashMap<Type, object> _storage = ImHashMap<Type, object>.Empty;

    public ProviderGraph(StoreOptions options)
    {
        _options = options;
    }

    public void Append<T>(DocumentProvider<T> provider) where T : notnull
    {
        lock (_storageLock)
        {
            _storage = _storage.AddOrUpdate(typeof(T), provider);
        }
    }

    public DocumentProvider<T> StorageFor<T>() where T : notnull
    {
        var documentType = typeof(T);

        // 9.0 (#4374): hoist _storage into a local for the unlocked fast path. The
        // JIT can't prove the second read sees the same ImHashMap reference as the
        // first (it isn't volatile), so it re-emits a field load on every TryFind.
        // Reading into a local gives the JIT a stable snapshot to work against and
        // shortens the fast path; the locked branch re-reads _storage on purpose
        // because Append() may have published a newer map.
        var snapshot = _storage;
        if (snapshot.TryFind(documentType, out var stored))
        {
            return stored.As<DocumentProvider<T>>();
        }

        // marten#6420: a document type that only the new version of a projection has. There is no prior version to read
        // while that one is incomplete, and a rebuild makes it incomplete again, so this is checked on every use.
        if (_onlyInNewVersion.TryFind(documentType, out var onlyNew)) return ifReady<T>(onlyNew);

        lock (_storageLock)
        {
            if (_storage.TryFind(documentType, out stored))
            {
                return stored.As<DocumentProvider<T>>();
            }

            if (documentType != typeof(IEvent) &&
                _options.Storage.FindMapping(documentType).Root is DocumentMapping { IsOnlyInNewVersion: true } root)
            {
                _onlyInNewVersion = _onlyInNewVersion.AddOrUpdate(documentType, new OnlyInNewVersion(root.DocumentType,
                    new NewProjectionVersionProviders(_options, new System.Collections.Generic.HashSet<Type> { root.DocumentType })));
            }
            else
            {
                return CreateDocumentProvider<T>();
            }
        }

        return ifReady<T>(_onlyInNewVersion.GetValueOrDefault(documentType)!);
    }

    private sealed record OnlyInNewVersion(Type Root, NewProjectionVersionProviders Providers);

    private ImHashMap<Type, OnlyInNewVersion> _onlyInNewVersion = ImHashMap<Type, OnlyInNewVersion>.Empty;

    internal delegate bool ReadinessCheck(Type documentType, out KeptProjection projection);

    /// <summary>
    ///     marten#6420: set by the store, which can find out
    /// </summary>
    internal ReadinessCheck? IsReady { get; set; }

    private DocumentProvider<T> ifReady<T>(OnlyInNewVersion source) where T : notnull
    {
        if (IsReady != null && !IsReady(source.Root, out var projection))
        {
            throw new ProjectionVersionNotReadyException(projection.Name, projection.Version, projection.PriorVersion);
        }

        return source.Providers.StorageFor<T>();
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    internal DocumentProvider<T> CreateDocumentProvider<T>() where T : notnull
    {
        var documentType = typeof(T);

        if (documentType == typeof(IEvent))
        {
            // Phase 4 (#4454): closed-shape event storage is the only path —
            // no codegen. EventGraph.AttachTypesSynchronously builds
            // ClosedShapeEventDocumentStorage directly.
            _options.EventGraph.AttachTypesSynchronously();

            _storage = _storage.AddOrUpdate(documentType, _options.EventGraph.Provider!);

            return _options.EventGraph.Provider!.As<DocumentProvider<T>>();
        }

        var mapping = _options.Storage.FindMapping(documentType);

        // marten#6420
        if (mapping.Root is DocumentMapping { IsKeptPriorVersion: true, FitsItsTable: false } prior)
        {
            _options.Storage.EnsurePriorVersionFitsItsTable(prior);
            mapping = _options.Storage.FindMapping(documentType);
        }

        switch (mapping)
        {
            case DocumentMapping m:
            {
                // W3 (#4404): the closed-shape DocumentProvider is now the
                // only document-storage path — the Roslyn-emitted
                // DocumentProviderBuilder route has been removed.
                try
                {
                    var closedShape = ClosedShapeRegistration.BuildSupportedProvider<T>(m);
                    _storage = _storage.AddOrUpdate(documentType, closedShape);
                    return closedShape;
                }
                catch (Exception e)
                {
                    if (e is InvalidOperationException && !mapping.DocumentType.IsPublic)
                    {
                        throw new InvalidOperationException(
                            $"Requested document type '{mapping.DocumentType.FullNameInCode()}' must be scoped as 'public' in order to be used as a document type inside of Marten",
                            e);
                    }

                    throw;
                }
            }
            case SubClassMapping s:
            {
                var slot = BuildSubClassProvider<T>(this, s);
                _storage = _storage.AddOrUpdate(documentType, slot);

                return slot;
            }
            case EventMapping em:
            {
                var storage = (IDocumentStorage<T>)em;
                // Event mappings never had a bulk loader (was a null slot pre-#4821) — the neutral
                // DocumentProvider suffices here.
                var slot = new DocumentProvider<T>(storage, storage, storage, storage);
                _storage = _storage.AddOrUpdate(documentType, slot);

                return slot;
            }
            default:
                throw new NotSupportedException("Unable to build document persistence handlers for " +
                                                mapping.DocumentType.FullNameInCode());
        }
    }

    /// <summary>
    ///     marten#6420: build the storage of a document type, and of its sub classes, again on its next use
    /// </summary>
    internal void Forget(Type documentType)
    {
        lock (_storageLock)
        {
            foreach (var type in _storage.Enumerate().Select(x => x.Key).Where(documentType.IsAssignableFrom).ToArray())
            {
                _storage = _storage.Remove(type);
            }
        }
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType — runtime code generation. See CreateDocumentProvider.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Document types are preserved at the StoreOptions / Schema.For<T>() boundary. See CreateDocumentProvider.")]
    internal static DocumentProvider<T> BuildSubClassProvider<T>(IProviderGraph graph, SubClassMapping mapping)
        where T : notnull
    {
        return typeof(SubClassLoader<,,>)
            .CloseAndBuildAs<ISubClassLoader<T>>(((IDocumentMapping)mapping).Root.DocumentType, mapping.DocumentType, mapping.IdType)
            .BuildPersistence(graph, mapping);
    }

    private interface ISubClassLoader<T> where T : notnull
    {
        DocumentProvider<T> BuildPersistence(IProviderGraph graph, SubClassMapping mapping);
    }

    private class SubClassLoader<TRoot, T, TId>: ISubClassLoader<T>
        where T : TRoot where TId : notnull where TRoot : notnull
    {
        public DocumentProvider<T> BuildPersistence(IProviderGraph graph, SubClassMapping mapping)
        {
            var inner = graph.StorageFor<TRoot>();

            var queryOnly =
                new SubClassDocumentStorage<T, TRoot, TId>((IDocumentStorage<TRoot, TId>)inner.QueryOnly, mapping);
            var lightweight =
                new SubClassDocumentStorage<T, TRoot, TId>((IDocumentStorage<TRoot, TId>)inner.Lightweight, mapping);
            var identityMap =
                new SubClassDocumentStorage<T, TRoot, TId>((IDocumentStorage<TRoot, TId>)inner.IdentityMap, mapping);
            var dirtyTracking =
                new SubClassDocumentStorage<T, TRoot, TId>((IDocumentStorage<TRoot, TId>)inner.DirtyTracking, mapping);

            var bulkLoader = new SubClassBulkLoader<T, TRoot>(((MartenDocumentProvider<TRoot>)inner).BulkLoader);
            return new MartenDocumentProvider<T>(bulkLoader, queryOnly, lightweight, identityMap, dirtyTracking);
        }
    }
}
