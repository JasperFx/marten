#nullable enable
using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Marten.Exceptions;
using Marten.Internal.CompiledQueries;
using Marten.Linq.Parsing;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Members.Dictionaries;

internal class DictionaryContainsKeyFilter: ISqlFragment, ICompiledQueryAwareFilter
{
    private readonly object? _key;
    private readonly IDictionaryMember _member;
    private readonly ISerializer _serializer;
    private readonly string _text;

    public DictionaryContainsKeyFilter(IDictionaryMember member, ISerializer serializer, ConstantExpression constant)
        : this(member, serializer, constant.Value)
    {
    }

    public DictionaryContainsKeyFilter(IDictionaryMember member, ISerializer serializer, object? value)
    {
        // Any(p => p.Key == SomeEnum.A) hands over the number, but the key is stored by name
        _key = value is not (null or string) && member.KeyType.IsEnum ? Enum.ToObject(member.KeyType, value) : value;
        _text = KeyFor(serializer, _key);
        _serializer = serializer;
        _member = member;
    }

    /// <summary>
    ///     The key as the dictionary's JSON object holds it: the string itself, an enum's name, or the serializer's
    ///     JSON of any other value, unquoted and unescaped when that JSON is a string (a Guid, a date).
    /// </summary>
    /// <remarks>
    ///     marten#6504: the key used to go into a <c>text[]</c> path literal as the serializer's JSON. System.Text.Json
    ///     escapes <c>+</c>, <c>&amp;</c>, <c>&lt;</c>, quotes and non-ASCII letters as <c>\uXXXX</c>, and in an array
    ///     literal a backslash only makes the next character literal, so <c>"a\u002Bb"</c> looked for the key
    ///     <c>au002Bb</c> and matched nothing. The key is a parameter now, which needs no escaping at all.
    /// </remarks>
    internal static string KeyFor(ISerializer serializer, object? value)
    {
        switch (value)
        {
            case string text:
                return text;
            case Enum:
                return value.ToString()!;
        }

        var json = serializer.ToCleanJson(value);
        if (json.Length >= 2 && json[0] == '"')
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.GetString()!;
        }

        return json;
    }

    public void Apply(ICommandBuilder builder)
    {
        // jsonb_exists(d.data #> '{Outer, Tags}', :key). The path segments are member names; the key is data, so it
        // goes in as a parameter rather than into the literal. The function is null when the dictionary is missing from
        // the JSON, and so would its negation be
        builder.Append("coalesce(jsonb_exists(d.data #> '{");
        builder.Append(string.Join(", ", _member.JsonPathSegments()));
        builder.Append("}', ");
        builder.AppendParameter(_text);
        builder.Append("), false)");
        builder.ReportToPlan(this);
    }

    // A compiled query binds a string key by its value. Any other key is there as text, which matches no member, and would
    // be frozen at the value the plan was built with
    public bool TryMatchValue(object value, MemberInfo member)
    {
        return _key is not string && CompiledQueryMemberReader.IsPlannedValue(_key, value, _serializer)
            ? throw notSupportedInCompiledQueries()
            : false;
    }

    public Action<Npgsql.NpgsqlParameter, object> BuildSetter()
    {
        throw notSupportedInCompiledQueries();
    }

    public string ParameterName { get; } = "NONE";

    private static Exception notSupportedInCompiledQueries()
    {
        return Marten.Exceptions.MartenErrorReference.BadLinq(
            "Marten does not (yet) support Dictionary.ContainsKey() in compiled queries with a key that is not a string");
    }
}
