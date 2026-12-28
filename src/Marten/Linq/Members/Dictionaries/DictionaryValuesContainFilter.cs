#nullable enable
using System;
using System.Reflection;
using Marten.Exceptions;
using Marten.Internal.CompiledQueries;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;
using CommandBuilder = Weasel.Postgresql.CommandBuilder;
using ConstantExpression = System.Linq.Expressions.ConstantExpression;


namespace Marten.Linq.Members.Dictionaries;

internal class DictionaryValuesContainFilter: ISqlFragment, ICompiledQueryAwareFilter
{
    private readonly IDictionaryMember _member;
    private readonly bool _isString;
    private readonly string _text;

    public DictionaryValuesContainFilter(IDictionaryMember member, ISerializer serializer, ConstantExpression constant)
        : this(member, serializer, constant.Value)
    {
    }

    public DictionaryValuesContainFilter(IDictionaryMember member, ISerializer serializer, object? value)
    {
        _member = member;

        _isString = value is string;
        _text = value as string ?? $"[{serializer.ToCleanJson(value)}]";
    }

    public void Apply(ICommandBuilder builder)
    {
        builder.Append("jsonb_path_query_array(");
        builder.Append(_member.TypedLocator);

        // The ? operator only finds strings, so any other value is compared as JSON (#6504)
        builder.Append(_isString ? ", '$.*') ? " : ", '$.*') @> ");
        builder.AppendParameter(_text, _isString ? NpgsqlDbType.Text : NpgsqlDbType.Jsonb);
        builder.Append(" = true");
    }

    // A compiled query binds a string by its raw value. JSON has no raw value to match, and would be frozen at the
    // value the plan was built with
    public bool TryMatchValue(object value, MemberInfo member)
    {
        return _isString ? false : throw notSupportedInCompiledQueries();
    }

    public Action<NpgsqlParameter, object> BuildSetter()
    {
        throw notSupportedInCompiledQueries();
    }

    public string ParameterName => "NONE";

    private static Exception notSupportedInCompiledQueries()
    {
        return Marten.Exceptions.MartenErrorReference.BadLinq(
            "The Dictionary.Values.Contains() queries are not (yet) supported in compiled queries");
    }
}
