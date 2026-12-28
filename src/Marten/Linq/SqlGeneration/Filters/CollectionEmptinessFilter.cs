#nullable enable
using System;
using System.Collections.Generic;
using Marten.Linq.Members;
using Marten.Linq.Parsing;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.SqlGeneration.Filters;

/// <summary>
///     Whether a collection is empty, or is not. A null collection is empty, and so is one that is missing from the
///     JSON because the document was stored before its class had the member.
/// </summary>
internal class CollectionEmptinessFilter: IReversibleWhereFragment, ICollectionAware
{
    private readonly bool _isEmpty;
    private readonly ICollectionMember _member;
    private readonly string _predicate;

    public CollectionEmptinessFilter(ICollectionMember member, bool isEmpty)
    {
        _member = member;
        _isEmpty = isEmpty;

        // deeply ashamed by the replace here, but it does work.
        var jsonPath = member.WriteJsonPath().Replace("[*]", "");

        // The type, because "== null" is also true for a collection that holds a null
        var notEmpty = $"(@.{jsonPath}.type() != \"null\" && @.{jsonPath}.size() > 0)";
        _predicate = isEmpty ? "!" + notEmpty : notEmpty;
    }

    public ISqlFragment Reverse()
    {
        return _isEmpty ? _member.NotEmpty : _member.IsEmpty;
    }

    public void Apply(ICommandBuilder builder)
    {
        builder.Append($"d.data @? '$ ? ({_predicate})'");
    }

    public bool CanReduceInChildCollection()
    {
        return false;
    }

    public ICollectionAwareFilter BuildFragment(ICollectionMember member, ISerializer serializer)
    {
        throw new NotSupportedException();
    }

    public bool SupportsContainment()
    {
        return false;
    }

    public void PlaceIntoContainmentFilter(ContainmentWhereFilter filter)
    {
        throw new NotSupportedException();
    }

    public bool CanBeJsonPathFilter()
    {
        return true;
    }

    public void BuildJsonPathFilter(ICommandBuilder builder, Dictionary<string, object> parameters)
    {
        builder.Append(_predicate);
    }

    public IEnumerable<DictionaryValueUsage> Values()
    {
        yield break;
    }
}
