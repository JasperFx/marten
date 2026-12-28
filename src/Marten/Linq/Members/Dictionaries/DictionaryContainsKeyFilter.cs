#nullable enable
using System;
using System.Reflection;
using Marten.Exceptions;
using Marten.Internal.CompiledQueries;
using Marten.Linq.Parsing;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Members.Dictionaries;

internal class DictionaryContainsKeyFilter: ISqlFragment, ICompiledQueryAwareFilter
{
    private readonly object? _key;
    private readonly IDictionaryMember _member;
    private MemberInfo? _queryMember;

    public DictionaryContainsKeyFilter(IDictionaryMember member, object? key)
    {
        _member = member;
        _key = key;
    }

    public virtual void Apply(ICommandBuilder builder)
    {
        // jsonb_exists(d.data #> '{Outer, Tags}', :key). The path segments are member names; the key is data, so it
        // goes in as a parameter rather than into the literal. The function is null when the dictionary is missing from
        // the JSON, and so would its negation be
        builder.Append("coalesce(jsonb_exists(d.data #> '{");
        builder.Append(string.Join(", ", _member.JsonPathSegments()));
        builder.Append("}', ");
        appendKey(builder);
        builder.Append("), false)");
        builder.ReportToPlan(this);
    }

    protected void appendKey(ICommandBuilder builder)
    {
        builder.AppendParameter(storedKey(_key), NpgsqlDbType.Text);
        ParameterName = builder.LastParameterName!;
    }

    private object storedKey(object? key)
    {
        return key == null ? DBNull.Value : _member.StoredKey(key);
    }

    public bool TryMatchValue(object value, MemberInfo member)
    {
        if (!CompiledQueryMemberReader.IsPlannedValue(_key, value, _member.Serializer))
        {
            return false;
        }

        if (_member.KeyType != typeof(string))
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq(
                "Marten does not (yet) support a dictionary key that is not a string in compiled queries");
        }

        _queryMember = member;
        return true;
    }

    public Action<NpgsqlParameter, object> BuildSetter()
    {
        var member = _queryMember!;
        return (parameter, query) =>
        {
            parameter.NpgsqlDbType = NpgsqlDbType.Text;
            parameter.Value = storedKey(CompiledQueryMemberReader.Read(member, query));
        };
    }

    public string ParameterName { get; private set; } = "NONE";
}

/// <summary>
///     Compares the key that <c>Keys.Any(k => ..)</c> reads, an element with the name the key is stored under
/// </summary>
internal class DictionaryKeyComparisonFilter: DictionaryContainsKeyFilter
{
    private readonly string _op;

    public DictionaryKeyComparisonFilter(IDictionaryMember member, object key, string op): base(member, key)
    {
        _op = op;
    }

    public override void Apply(ICommandBuilder builder)
    {
        builder.Append($"data {_op} ");
        appendKey(builder);
        builder.ReportToPlan(this);
    }
}
