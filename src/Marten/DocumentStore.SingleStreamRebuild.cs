#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace Marten;

// marten#6214 / jasperfx#1322: the store-agnostic single-stream rebuild, forwarded to Advanced.RebuildSingleStreamAsync<T>
public partial class DocumentStore
{
    private static readonly ConcurrentDictionary<(Type DocumentType, bool Guid, bool Tenant), MethodInfo>
        _singleStreamRebuilds = new();

    bool IEventStore.SupportsSingleStreamRebuild => true;

    /// <summary>jasperfx#1420: <c>Advanced.RebuildSingleTagAsync&lt;T&gt;</c> rebuilds one tag value's document.</summary>
    bool IEventStore.SupportsSingleTagRebuild => true;

    /// <summary>
    /// jasperfx#1420: <c>Advanced.RebuildSingleTagAsync&lt;T&gt;</c> for a document type known only as a <see cref="Type" />.
    /// </summary>
    Task IEventStore.RebuildSingleTagAsync(Type documentType, object tagValue, string? tenantId,
        CancellationToken token)
        => Advanced.RebuildSingleTagAsync(documentType, tagValue, tenantId, token);

    /// <summary>
    /// marten#6214: <c>Advanced.RebuildSingleStreamAsync&lt;T&gt;</c> for a document type known only as a
    /// <see cref="Type" />. The same three paths (marten#6071): through this process's daemon when it runs the shard,
    /// refused when the shard is live on another node, otherwise aggregated and stored here. Inline and live
    /// projections take the last.
    /// </summary>
    Task IEventStore.RebuildSingleStreamAsync(Type documentType, object streamIdentity, string? tenantId,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(documentType);

        var aggregates = Options.Projections.All
            .Where(x => x is IAggregateProjection aggregate && aggregate.AggregateType == documentType).ToArray();

        if (aggregates.Length == 0)
        {
            throw new ArgumentException(
                $"No projection of this store produces {documentType.FullNameInCode()}, so there is no single-stream projection document to rebuild.",
                nameof(documentType));
        }

        var projection = aggregates.FirstOrDefault(x =>
                             ((IAggregateProjection)x).Scope == AggregationScope.SingleStream)
                         ?? throw notSingleStream(aggregates[0].Name, documentType);

        return rebuildSingleStreamAsync(projection.Name, documentType, streamIdentity, tenantId, token);
    }

    /// <summary>
    /// marten#6214: the document-type overload for the single-stream projection registered under
    /// <paramref name="projectionName" /> (its name without a version suffix, as <c>ShardName.Name</c> carries it).
    /// </summary>
    Task IEventStore.RebuildSingleStreamAsync(string projectionName, object streamIdentity, string? tenantId,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        var projection = Options.Projections.All.FirstOrDefault(x => x.Name == projectionName)
                         ?? throw new ArgumentException(
                             $"No projection of this store is named '{projectionName}'. Known projections: {string.Join(", ", Options.Projections.All.Select(x => x.Name).Distinct())}.",
                             nameof(projectionName));

        if (projection is not IAggregateProjection { Scope: AggregationScope.SingleStream } aggregate)
        {
            throw notSingleStream(projectionName, null);
        }

        return rebuildSingleStreamAsync(projectionName, aggregate.AggregateType, streamIdentity, tenantId, token);
    }

    private static InvalidOperationException notSingleStream(string projectionName, Type? documentType)
        => new(documentType == null
            ? $"Projection '{projectionName}' is not a single-stream aggregation, so it has no one-stream document to rebuild."
            : $"{documentType.FullNameInCode()} is produced by projection '{projectionName}', which is not a single-stream aggregation, so it has no one-stream document to rebuild.");

    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "The document type is a projected aggregate the store already builds storage and code for.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "The document type is a projected aggregate the store already builds storage and code for.")]
    private Task rebuildSingleStreamAsync(string projectionName, Type documentType, object streamIdentity,
        string? tenantId, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(streamIdentity);

        // Checked here so the refusal is the contract's, not whatever the generic path throws for a wrong id
        var byGuid = Options.EventGraph.StreamIdentity == StreamIdentity.AsGuid;
        var expected = byGuid ? typeof(Guid) : typeof(string);
        if (streamIdentity.GetType() != expected)
        {
            throw new ArgumentOutOfRangeException(nameof(streamIdentity),
                $"Projection '{projectionName}' is keyed by {expected.FullNameInCode()}, but the identity to rebuild was a {streamIdentity.GetType().FullNameInCode()}.");
        }

        // A null tenant is the default tenant: the overloads without one open a default-tenant session
        var withTenant = tenantId != null;
        var method = _singleStreamRebuilds.GetOrAdd((documentType, byGuid, withTenant), key =>
        {
            var parameters = key.Tenant
                ? new[] { key.Guid ? typeof(Guid) : typeof(string), typeof(string), typeof(CancellationToken) }
                : new[] { key.Guid ? typeof(Guid) : typeof(string), typeof(CancellationToken) };

            return typeof(AdvancedOperations).GetMethods()
                .Single(m => m.Name == nameof(AdvancedOperations.RebuildSingleStreamAsync)
                             && m.IsGenericMethodDefinition
                             && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters))
                .MakeGenericMethod(key.DocumentType);
        });

        var arguments = withTenant
            ? new[] { streamIdentity, tenantId!, (object)token }
            : new[] { streamIdentity, (object)token };

        try
        {
            return (Task)method.Invoke(Advanced, arguments)!;
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
    }
}
