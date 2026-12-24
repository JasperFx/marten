using Marten.Events.Aggregation;
using JasperFx.Events.Aggregation;
using Marten.Schema;

namespace Marten.Events.Projections;

/// <summary>
/// Makes several modifications to the documents of projections
/// </summary>
internal class ProjectionDocumentPolicy : IDocumentPolicy
{
    public void Apply(DocumentMapping mapping)
    {
        if (mapping.StoreOptions.Projections == null) return;

        if (mapping.StoreOptions.Projections.VersionFor(mapping).Projection is IAggregateProjection projection &&
            projection.AggregateType == mapping.DocumentType)
        {
            mapping.UseOptimisticConcurrency = false;
            mapping.Metadata.Version.Enabled = false;
            mapping.UseNumericRevisions = true;
            mapping.Metadata.Revision.Enabled = true;

            if (projection is IMartenAggregateProjection m)
            {
                m.ConfigureAggregateMapping(mapping, mapping.StoreOptions);
            }
        }
    }
}

internal class ProjectionVersionAliasPolicy : IDocumentPolicy
{
    public void Apply(DocumentMapping mapping)
    {
        if (mapping.StoreOptions.Projections == null) return;

        if (mapping.StoreOptions.Storage.IsBuildingWithoutVersion(mapping.DocumentType)) return;

        // marten#6420: while the prior version is kept, a type's mapping is that version's, and the version the
        // code moves to has a mapping of its own next to it
        var projected = mapping.StoreOptions.Projections.VersionFor(mapping);
        if (projected.TableOf is { } current) mapping.TakeTableNameOf(current, mapping.StoreOptions);

        if (projected.HasVersionInTableName)
        {
            var suffix = "_" + projected.Version;
            if (!mapping.Alias.EndsWith(suffix))
            {
                mapping.Alias += suffix;
            }
        }
    }
}
