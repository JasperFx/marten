#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Marten.Exceptions;
using Marten.Linq.Parsing;
using Marten.Linq.Parsing.Operators;
using Marten.Util;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Members.ValueCollections;

public class SimpleElementMember: IQueryableMember, IComparableMember
{
    private readonly Func<object, string>? _enumName;

    public SimpleElementMember(Type memberType, string pgType)
    {
        MemberType = memberType;
        PgType = pgType;
        RawLocator = TypedLocator = "data";
        MemberName = "Element";
    }

    /// <param name="serializer">Asked for the name of an enum element that it stores as a string</param>
    internal SimpleElementMember(Type memberType, string pgType, ISerializer serializer): this(memberType, pgType)
    {
        var elementType = Nullable.GetUnderlyingType(memberType) ?? memberType;
        if (elementType.IsEnum && serializer.EnumStorage == EnumStorage.AsString)
        {
            _enumName = value => EnumMemberNames.Of(serializer, elementType, value);
        }
    }

    public string PgType { get; }

    public virtual ISqlFragment CreateComparison(string op, ConstantExpression constant)
    {
        if (constant.Value == null)
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten cannot search for null values in collections");
        }

        return new ElementComparisonFilter(_enumName?.Invoke(constant.Value) ?? constant.Value(), op);
    }

    public string MemberName { get; }

    public Type MemberType { get; }

    public void Apply(ICommandBuilder builder)
    {
        builder.Append("data");
    }

    public string NullTestLocator => RawLocator;
    public string JsonPathSegment { get; } = "data";
    public string TypedLocator { get; }
    public string RawLocator { get; } = "data";
    public string JSONBLocator { get; } = "data";

    public string BuildOrderingExpression(Ordering ordering, CasingRule casingRule)
    {
        return "data";
    }

    public IQueryableMember[] Ancestors { get; } = Array.Empty<IQueryableMember>();

    public Dictionary<string, object> FindOrPlaceChildDictionaryForContainment(Dictionary<string, object> dict)
    {
        throw new NotSupportedException();
    }

    public void PlaceValueInDictionaryForContainment(Dictionary<string, object> dict, ConstantExpression constant)
    {
        throw new NotSupportedException();
    }

    public string LocatorForIncludedDocumentId => TypedLocator;

    public virtual string SelectorForDuplication(string pgType)
    {
        return $"CAST({RawLocator.RemoveTableAlias("d")} as {pgType})";
    }
}
