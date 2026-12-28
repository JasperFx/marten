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
    private readonly string _key;
    private readonly IDictionaryMember _member;

    public DictionaryContainsKeyFilter(IDictionaryMember member, ISerializer serializer, ConstantExpression constant)
        : this(member, serializer, constant.Value)
    {
    }

    public DictionaryContainsKeyFilter(IDictionaryMember member, ISerializer serializer, object? value)
    {
        _key = KeyFor(serializer, value);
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
        // goes in as a parameter rather than into the literal
        builder.Append("jsonb_exists(d.data #> '{");
        builder.Append(string.Join(", ", _member.JsonPathSegments()));
        builder.Append("}', ");
        builder.AppendParameter(_key);
        builder.Append(")");
    }

    public bool TryMatchValue(object value, MemberInfo member)
    {
        throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten does not (yet) support Dictionary.ContainsKey() in compiled queries");
    }

    public Action<Npgsql.NpgsqlParameter, object> BuildSetter()
    {
        throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten does not (yet) support Dictionary.ContainsKey() in compiled queries");
    }

    public string ParameterName { get; } = "NONE";
}
