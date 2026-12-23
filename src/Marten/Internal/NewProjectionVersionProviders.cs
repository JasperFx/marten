#nullable enable
using System;
using System.Collections.Generic;
using ImTools;
using JasperFx.Core.Reflection;
using Marten.Internal.ClosedShape;
using Marten.Schema;

namespace Marten.Internal;

/// <summary>
///     marten#6420: the document storage of projections that keep their prior version, at the version the code is moving
///     to. Every other document type comes from the store's own providers, which serve the prior version, so a session
///     that is not bound to a set like this one never looks here.
/// </summary>
internal sealed class NewProjectionVersionProviders: IProviderGraph
{
    private readonly StoreOptions _options;
    private readonly IReadOnlySet<Type> _documentTypes;
    private readonly System.Threading.Lock _storageLock = new();
    private ImHashMap<Type, object> _storage = ImHashMap<Type, object>.Empty;

    /// <param name="options"></param>
    /// <param name="documentTypes">The aggregates of the projections to use the new version of</param>
    public NewProjectionVersionProviders(StoreOptions options, IReadOnlySet<Type> documentTypes)
    {
        _options = options;
        _documentTypes = documentTypes;
    }

    public DocumentProvider<T> StorageFor<T>() where T : notnull
    {
        if (_storage.TryFind(typeof(T), out var stored))
        {
            return stored.As<DocumentProvider<T>>();
        }

        lock (_storageLock)
        {
            if (_storage.TryFind(typeof(T), out stored))
            {
                return stored.As<DocumentProvider<T>>();
            }

            var provider = buildProvider<T>();
            _storage = _storage.AddOrUpdate(typeof(T), provider);
            return provider;
        }
    }

    public void Append<T>(DocumentProvider<T> provider) where T : notnull
    {
        lock (_storageLock)
        {
            _storage = _storage.AddOrUpdate(typeof(T), provider);
        }
    }

    /// <summary>
    ///     The mapping of the new version for a document type, or for one of its sub classes. Null for a type these
    ///     providers do not have a new version of.
    /// </summary>
    public DocumentMapping? NewVersionOf(Type documentType)
    {
        // The event mappings have no document mapping as their root
        if (_options.Storage.FindMapping(documentType).Root is not DocumentMapping root ||
            !_documentTypes.Contains(root.DocumentType))
        {
            return null;
        }

        if (root.IsKeptPriorVersion && root.NewVersion == null)
        {
            throw new InvalidOperationException(
                $"{documentType.FullNameInCode()} is not part of the new version of its projection any more. Read it with a session that uses the prior version.");
        }

        return root.IsOnlyInNewVersion ? root : root.NewVersion;
    }

    /// <summary>
    ///     Whether these providers are about the new version of the projection of a document type
    /// </summary>
    public bool Uses(Type documentType) => _documentTypes.Contains(documentType);

    private DocumentProvider<T> buildProvider<T>() where T : notnull
    {
        if (NewVersionOf(typeof(T)) is not { } mapping) return _options.Providers.StorageFor<T>();

        if (mapping.DocumentType == typeof(T))
        {
            return ClosedShapeRegistration.BuildSupportedProvider<T>(mapping);
        }

        foreach (var subClass in mapping.SubClasses)
        {
            if (subClass.DocumentType == typeof(T)) return ProviderGraph.BuildSubClassProvider<T>(this, subClass);
        }

        throw new ArgumentOutOfRangeException(nameof(T), $"{typeof(T).FullNameInCode()} is not a sub class of {mapping.DocumentType.FullNameInCode()}");
    }
}
