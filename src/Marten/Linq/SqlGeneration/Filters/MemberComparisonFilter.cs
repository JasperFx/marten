#nullable enable
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using JasperFx.Core.Reflection;
using Marten.Linq.Members;
using Marten.Linq.Parsing;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.SqlGeneration.Filters;

public class MemberComparisonFilter: ComparisonFilter, ICollectionAware
{
    public MemberComparisonFilter(IQueryableMember member, ISqlFragment right, string op): base(member, right, op)
    {
        Member = member;
    }

    public IQueryableMember Member { get; }

    // The result of ToUpper(), ToLower() or Trim() is not in the JSON, so only SQL can compare it
    private bool comparesStoredValue =>
        Right is CommandParameter && Member is not StringMember { Member: MethodInfo };

    public bool CanReduceInChildCollection()
    {
        return Op == "=" && comparesStoredValue && !Member.IsBehindPosition();
    }

    public ICollectionAwareFilter BuildFragment(ICollectionMember member, ISerializer serializer)
    {
        var fragment = new ContainmentWhereFilter(member, serializer);
        var value = Right.As<CommandParameter>().Value;
        fragment.PlaceMemberValue(Member, Expression.Constant(value));
        fragment.Usage = ContainmentUsage.Collection;

        return fragment;
    }

    public bool SupportsContainment()
    {
        return CanReduceInChildCollection();
    }

    public void PlaceIntoContainmentFilter(ContainmentWhereFilter filter)
    {
        filter.PlaceMemberValue(Member, Expression.Constant(Right.As<CommandParameter>().Value));
    }

    public bool CanBeJsonPathFilter()
    {
        return comparesStoredValue;
    }

    public void BuildJsonPathFilter(ICommandBuilder builder, Dictionary<string, object> parameters)
    {
        var rawValue = Right.As<CommandParameter>().Value!;
        var parameter = parameters.AddJsonPathParameter(rawValue);

        builder.Append("@.");
        Member.WriteJsonPath(builder);
        builder.Append(" ");

        builder.Append(Op.CorrectJsonPathOperator());
        builder.Append(" ");
        builder.Append(parameter);
    }

    public IEnumerable<DictionaryValueUsage> Values()
    {
        var rawValue = Right.As<CommandParameter>().Value!;
        yield return new DictionaryValueUsage(rawValue);
    }
}
