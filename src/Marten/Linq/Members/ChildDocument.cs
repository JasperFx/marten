#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Linq.SqlGeneration.Filters;
using NpgsqlTypes;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Members;

internal class ChildDocument: QueryableMember, IQueryableMemberCollection, IComparableMember
{
    private readonly StoreOptions _options;
    private ImHashMap<string, IQueryableMember> _members = ImHashMap<string, IQueryableMember>.Empty;


    public ChildDocument(StoreOptions options, IQueryableMember parent, Casing casing, MemberInfo member): base(
        parent, casing, member)
    {
        _options = options;

        RawLocator = TypedLocator = $"{parent.RawLocator} -> '{MemberName}'";

        NullTestLocator = $"{parent.RawLocator} ->> '{MemberName}'";

        ElementType = member.GetMemberType()!;
    }

    public override ISqlFragment CreateComparison(string op, ConstantExpression constant)
    {
        var value = constant?.Value;
        if (value == null)
        {
            switch (op)
            {
                case "=":
                    return new IsNullFilter(this);

                case "!=":
                    return new IsNotNullFilter(this);
            }
        }

        // #6332: compare the stored JSON with the value as this store serializes it. That is right whatever the
        // value serializes to: the bare value a strong-typed value's JsonConverter writes ("a@b.com" or 42), or an
        // object ({"Value": "a@b.com"}), which jsonb compares member by member regardless of order
        if (value != null && op is "=" or "!=")
        {
            var json = _options.Serializer().ToJson(value);
            return new ComparisonFilter(this, new CommandParameter(json, NpgsqlDbType.Jsonb), op);
        }

        throw MartenErrorReference.BadLinq(unsupportedComparisonMessage(op, value));
    }

    private string unsupportedComparisonMessage(string op, object? value)
    {
        var typeName = ElementType.ShortNameInCode();
        var message = $"Marten can't use '{op}' on x.{Member.Name} because {typeName} is stored as JSON rather than as a "
                      + "single value. '==' and '!=' compare the stored JSON with the value and work as they are.";

        var json = value == null ? null : tryWriteJson(value);
        var storedAsObject = json != null && json.TrimStart().StartsWith('{');
        var storedAsBareValue = json != null && !storedAsObject;

        if (!storedAsObject)
        {
            message += $" If {typeName} wraps a single value and serializes as that bare value, as a strong-typed value "
                       + $"with a JsonConverter does, register it with opts.RegisterValueType(typeof({typeName})) "
                       + "and Marten queries, orders and indexes it as that value.";
        }

        if (!storedAsBareValue)
        {
            message += $" If {typeName} serializes as an object, compare one of its members instead, such as "
                       + $"x.{Member.Name}.{innerMemberName()}. That only matches when the stored JSON has that member: a "
                       + "JsonConverter that writes the bare value leaves no member to find, and the query silently "
                       + "matches nothing.";
        }

        return message;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only names the wrapped member in an error message, and falls back to a placeholder when it can't be read.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Only names the wrapped member in an error message, and falls back to a placeholder when it can't be read.")]
    private string innerMemberName()
    {
        try
        {
            return ValueTypeInfo.ForType(ElementType).ValueProperty.Name;
        }
        catch (Exception)
        {
            return "<member>";
        }
    }

    private string? tryWriteJson(object value)
    {
        try
        {
            return _options.Serializer().ToJson(value);
        }
        catch (Exception)
        {
            // Only shapes an error message
            return null;
        }
    }

    public Type ElementType { get; }


    public override IQueryableMember FindMember(MemberInfo member)
    {
        if (_members.TryFind(member.Name, out var m))
        {
            return m;
        }

        m = _options.CreateQueryableMember(member, this);
        _members = _members.AddOrUpdate(member.Name, m);

        return m;
    }

    public override void ReplaceMember(MemberInfo member, IQueryableMember queryableMember)
    {
        _members = _members.AddOrUpdate(member.Name, queryableMember);
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public IEnumerator<IQueryableMember> GetEnumerator()
    {
        return _members.Enumerate().Select(x => x.Value).GetEnumerator();
    }
}
