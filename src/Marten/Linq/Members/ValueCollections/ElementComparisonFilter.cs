#nullable enable
using System;
using System.Collections.Generic;
using JasperFx.Core.Reflection;
using Marten.Linq.Parsing;
using Marten.Linq.SqlGeneration.Filters;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Members.ValueCollections;

internal class ElementComparisonFilter: ISqlFragment, ICollectionAware
{
    public ElementComparisonFilter(object value, string op)
    {
        Value = value;
        Op = op;
    }

    public object Value { get; }
    public string Op { get; }

    public IEnumerable<DictionaryValueUsage> Values()
    {
        yield return new DictionaryValueUsage(Value);
    }

    bool ICollectionAware.CanReduceInChildCollection()
    {
        // Containment says that some element equals the value, and negated that none does. The other operators, != among
        // them, flow on to the jsonpath strategy
        if (Op != "=") return false;
        if (Value == null) return false;
        if (Value.GetType().IsDateTime()) return false;
        if (Value is DateTimeOffset || Value is DateTimeOffset?) return false;
        return true;
    }

    ICollectionAwareFilter ICollectionAware.BuildFragment(ICollectionMember member, ISerializer serializer)
    {
        return ContainmentWhereFilter.ForValue(member, Value, serializer);
    }

    bool ICollectionAware.SupportsContainment()
    {
        // Little goofy. Make it do its own thing
        return false;
    }

    void ICollectionAware.PlaceIntoContainmentFilter(ContainmentWhereFilter filter)
    {
        throw new NotSupportedException();
    }

    public bool CanBeJsonPathFilter()
    {
        return true;
    }

    public void BuildJsonPathFilter(ICommandBuilder builder, Dictionary<string, object> parameters)
    {
        var parameter = parameters.AddJsonPathParameter(Value);

        builder.Append("@ ");
        builder.Append(Op.CorrectJsonPathOperator());
        builder.Append(" ");
        builder.Append(parameter);
    }

    void ISqlFragment.Apply(ICommandBuilder builder)
    {
        // rendered inside an exploded-element context (correlated EXISTS derived
        // table or the legacy explode CTE), where the element is the typed "data"
        // column
        builder.Append("data ");
        // A null element differs from any value, as it does in jsonpath
        builder.Append(Op == "!=" ? "is distinct from" : Op);
        builder.Append(" ");
        builder.AppendParameter(Value);
    }
}
