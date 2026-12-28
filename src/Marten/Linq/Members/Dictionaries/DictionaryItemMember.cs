#nullable enable
using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Linq.Parsing;
using Marten.Linq.SqlGeneration.Filters;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Members.Dictionaries;

internal class DictionaryItemMember<TKey, TValue>: QueryableMember, IComparableMember where TKey: notnull where TValue: notnull
{
    public DictionaryItemMember(DictionaryMember<TKey, TValue> parent, TKey key)
        : base(parent, parent.StoredKey(key), typeof(TValue))
    {
        Parent = parent;
        Key = key;

        // The key is a runtime value (see SimpleExpression: it comes from the indexer
        // argument evaluated at query-build time, so it is NOT restricted to compile-time
        // literals and can be attacker-influenced in "filter by attribute name" patterns).
        // It is inlined into a single-quoted JSON-path literal, so escape embedded single
        // quotes to keep it as data and prevent SQL injection — mirroring the escaping in
        // Ordering.BuildNgramRankExpression. The comparison value is already parameterized.
        var escapedKey = MemberName.Replace("'", "''");
        RawLocator = TypedLocator = $"{Parent.TypedLocator} ->> '{escapedKey}'";
        JSONBLocator = $"{Parent.TypedLocator} -> '{escapedKey}'";

        // A name in a jsonpath, which is written into a single-quoted SQL literal too. The JSON escaping covers both,
        // because it writes a single quote as \u0027
        JsonPathSegment = $"\"{JsonEncodedText.Encode(MemberName)}\"";

        if (typeof(TValue) != typeof(string))
        {
            var pgType = PostgresqlProvider.Instance.GetDatabaseType(MemberType, parent.Serializer.EnumStorage);

            TypedLocator = $"CAST({TypedLocator} as {pgType})";
        }
    }

    public DictionaryMember<TKey, TValue> Parent { get; }
    public TKey Key { get; }

    public override IQueryableMember FindMember(MemberInfo member)
    {
        // The text of a string is the string itself, and CreateComparison() reads an object as the type it is compared with
        if (member.Name == nameof(ToString) && (typeof(TValue) == typeof(string) || typeof(TValue) == typeof(object)))
        {
            return this;
        }

        // ToUpper(), ToLower(), Trim() and Length
        if (typeof(TValue) == typeof(string))
        {
            return new StringMember(this, Casing.Default, member)
            {
                RawLocator = RawLocator, TypedLocator = TypedLocator
            }.FindMember(member);
        }

        // Value and HasValue, which the base class would take for the ones of a nullable on any other type too
        if (typeof(TValue).IsNullable())
        {
            return base.FindMember(member);
        }

        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            $"Marten does not (yet) support member {typeof(TValue).ShortNameInCode()}.{member.Name} of a dictionary value");
    }

    public override ISqlFragment CreateComparison(string op, ConstantExpression constant)
    {
        if (typeof(TValue) == typeof(object))
        {
            var value = constant.Value();
            if (value == null)
            {
                return base.CreateComparison(op, constant);
            }

            var valueType = value.GetType();
            if (valueType.IsEnum)
            {
                throw Marten.Exceptions.MartenErrorReference.BadLinq(
                    "Marten does not (yet) support enumeration values as Dictionary values");
            }

            var pgType = PostgresqlProvider.Instance.GetDatabaseType(valueType, EnumStorage.AsInteger);

            // A number is cast from JSON, where 1.0 is an integer as well. The text of a string is not JSON
            var locator = valueType.IsNumeric() || valueType == typeof(bool) ? TypedLocator : RawLocator;
            return new LocatorFragment($"CAST({locator} as {pgType}) {op} {LocatorFragment.Parameter}", value);
        }

        var enumType = Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue);
        if (enumType.IsEnum && Parent.Serializer.EnumStorage == EnumStorage.AsString && constant.UnwrapValue() is { } member)
        {
            if (op is not ("=" or "!="))
            {
                throw Marten.Exceptions.MartenErrorReference.BadLinq(
                    $"Marten does not (yet) support the {op} operator for an enumeration value of a dictionary that is stored as a string");
            }

            constant = Expression.Constant(EnumMemberNames.Of(Parent.Serializer, enumType, member));
        }

        return base.CreateComparison(op, constant);
    }
}
