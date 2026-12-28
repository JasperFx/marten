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
    private readonly string _text;
    private readonly object? _value;

    public DictionaryValuesContainFilter(IDictionaryMember member, ISerializer serializer, ConstantExpression constant)
        : this(member, serializer, constant.Value)
    {
    }

    public DictionaryValuesContainFilter(IDictionaryMember member, ISerializer serializer, object? value)
    {
        _member = member;
        _value = value;

        _text = value as string ?? $"[{serializer.ToCleanJson(value)}]";
    }

    public void Apply(ICommandBuilder builder)
    {
        builder.Append("jsonb_path_query_array(");
        builder.Append(_member.TypedLocator);

        // The ? operator only finds strings, so any other value is compared as JSON (#6504)
        builder.Append(_value is string ? ", '$.*') ? " : ", '$.*') @> ");
        builder.AppendParameter(_text, _value is string ? NpgsqlDbType.Text : NpgsqlDbType.Jsonb);
        builder.Append(" = true");
        builder.ReportToPlan(this);
    }

    // A compiled query binds a string by its raw value. JSON has no raw value to match, and would be frozen at the
    // value the plan was built with
    public bool TryMatchValue(object value, MemberInfo member)
    {
        return _value is not string && CompiledQueryMemberReader.IsPlannedValue(_value, value, _member.Serializer)
            ? throw notSupportedInCompiledQueries()
            : false;
    }

    public Action<NpgsqlParameter, object> BuildSetter()
    {
        throw notSupportedInCompiledQueries();
    }

    public string ParameterName => "NONE";

    private static Exception notSupportedInCompiledQueries()
    {
        return Marten.Exceptions.MartenErrorReference.BadLinq(
            "Marten does not (yet) support Dictionary.Values.Contains() in compiled queries with a value that is not a string");
    }
}
