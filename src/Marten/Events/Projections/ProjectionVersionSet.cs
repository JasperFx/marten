#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using ImTools;
using JasperFx.Core;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Internal;

namespace Marten.Events.Projections;

/// <summary>
///     marten#6420: what a session that uses the new version of one or more projections works with, instead of the prior
///     version everybody else reads. The daemon has one for each projection it builds the new version of.
/// </summary>
internal sealed class ProjectionVersionSet
{
    private readonly DocumentStore _store;

    public ProjectionVersionSet(DocumentStore store, IReadOnlyList<KeptProjection> projections)
    {
        _store = store;
        Projections = projections;
        var providers = new NewProjectionVersionProviders(store.Options,
            projections.Select(x => x.DocumentType).ToHashSet());
        Providers = providers;
        Schema = new NewProjectionVersionSchema(store.Options, providers);
        CompiledQueries = new CompiledQueryCollections(store);
    }

    /// <summary>
    ///     The projections this set has the new version of
    /// </summary>
    public IReadOnlyList<KeptProjection> Projections { get; }

    public IProviderGraph Providers { get; }

    /// <summary>
    ///     The names of the tables that <see cref="Providers" /> read and write
    /// </summary>
    public IDocumentSchemaResolver Schema { get; }

    /// <summary>
    ///     The shards of the new version that write a document type. Null for a type this set does not have.
    /// </summary>
    public ShardName[]? ShardsPublishing(Type documentType)
    {
        var projection = Projections.FirstOrDefault(x => x.DocumentType.IsAssignableFrom(documentType));
        return projection == null
            ? null
            : _store.Options.Projections.AllShards()
                .Where(x => x.Name.Name.EqualsIgnoreCase(projection.Name) && x.Name.Version == projection.Version)
                .Select(x => x.Name)
                .ToArray();
    }

    // The SQL of a compiled query names the table
    public CompiledQueryCollections CompiledQueries { get; }
}

/// <summary>
///     marten#6420: a projection whose code keeps the prior version next to the version it is moving to.
/// </summary>
internal sealed record KeptProjection(string Name, uint Version, uint PriorVersion, Type DocumentType, AsyncOptions Options);
