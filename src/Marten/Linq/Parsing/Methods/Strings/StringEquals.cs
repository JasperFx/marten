#nullable enable
using System;
using System.Linq.Expressions;
using System.Reflection;
using JasperFx.Core.Reflection;
using Marten.Internal.CompiledQueries;
using Marten.Linq.Members;
using Marten.Linq.Members.ValueCollections;
using Marten.Linq.SqlGeneration.Filters;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Parsing.Methods.Strings;

internal class StringEquals: StringComparisonParser
{
    public StringEquals(): base(
        ReflectionHelper.GetMethod<string>(s => s.Equals(string.Empty))!,
        ReflectionHelper.GetMethod<string>(s => s.Equals(string.Empty, StringComparison.CurrentCulture))!,
        ReflectionHelper.GetMethod(() => string.Equals(string.Empty, string.Empty))!,
        ReflectionHelper.GetMethod(() => string.Equals(string.Empty, string.Empty, StringComparison.CurrentCulture))!)
    {
    }

    protected override ISqlFragment buildFilter(bool caseInsensitive, IQueryableMember member, CommandParameter value)
    {
        if (caseInsensitive)
        {
            return new StringEqualsIgnoreCaseFilter(member, value);
        }

        return member is SimpleElementMember element
            ? element.CreateComparison("=", Expression.Constant(value.Value))
            : new MemberComparisonFilter(member, value, "=");
    }
}

internal class StringEqualsIgnoreCaseFilter : ISqlFragment, ICompiledQueryAwareFilter
{
    public IQueryableMember Member { get; }
    public CommandParameter Value { get; }
    private readonly string _rawValue;
    private MemberInfo? _queryMember;

    public StringEqualsIgnoreCaseFilter(IQueryableMember member, CommandParameter value)
    {
        Member = member;
        _rawValue = value.Value as string ?? string.Empty;
        Value = new CommandParameter(StringComparisonParser.EscapeValue(_rawValue));
    }

    public void Apply(ICommandBuilder builder)
    {
        builder.Append(Member.RawLocator);
        builder.Append(StringComparisonParser.CaseInSensitiveLike);
        builder.AppendParameter(StringComparisonParser.EscapeValue(_rawValue));
        ParameterName = builder.LastParameterName;
        builder.ReportToPlan(this);
    }

    public bool TryMatchValue(object value, MemberInfo member)
    {
        if (_rawValue.Equals(value))
        {
            _queryMember = member;
            return true;
        }

        return false;
    }

    public Action<NpgsqlParameter, object> BuildSetter()
    {
        var member = _queryMember!;
        return (parameter, query) =>
        {
            var raw = (string?)CompiledQueryMemberReader.Read(member, query) ?? string.Empty;
            parameter.NpgsqlDbType = NpgsqlDbType.Varchar;
            parameter.Value = StringComparisonParser.EscapeValue(raw);
        };
    }

    public string? ParameterName { get; private set; }
}
