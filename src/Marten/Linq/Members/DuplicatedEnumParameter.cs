#nullable enable
using System;
using System.Linq;
using System.Reflection;
using Marten.Internal.CompiledQueries;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Members;

/// <summary>
///     An enum value, or a list of them, compared with a duplicated field. The column holds the number or the declared
///     name of a member, by <see cref="AdvancedOptions.DuplicatedFieldEnumStorage" />, whatever the serializer stores in
///     the document.
/// </summary>
internal class DuplicatedEnumParameter: ISqlFragment, ICompiledQueryAwareFilter
{
    private readonly DuplicatedField _field;
    private readonly ISerializer _serializer;
    private readonly object[] _values;
    private readonly MemberInfo?[] _queryMembers;
    private readonly bool _isList;

    public DuplicatedEnumParameter(DuplicatedField field, ISerializer serializer, object value)
        : this(field, serializer, new[] { value })
    {
        _isList = false;
    }

    public DuplicatedEnumParameter(DuplicatedField field, ISerializer serializer, Array values)
    {
        _field = field;
        _serializer = serializer;

        // C# compares an enum member as its number
        _values = values.Cast<object>().Select(x => Enum.ToObject(field.EnumType!, x)).ToArray();
        _queryMembers = new MemberInfo?[_values.Length];
        _isList = true;
    }

    private NpgsqlDbType dbType => _isList ? NpgsqlDbType.Array | _field.DbType : _field.DbType;

    public void Apply(ICommandBuilder builder)
    {
        builder.AppendParameter(inColumnForm(_values), dbType);
        ParameterName = builder.LastParameterName!;
        builder.ReportToPlan(this);
    }

    private object inColumnForm(object[] values)
    {
        var stored = values.Select(_field.ParseObject);
        if (!_isList)
        {
            return stored.Single() ?? DBNull.Value;
        }

        return _field.DbType == NpgsqlDbType.Integer ? stored.Cast<int>().ToArray() : stored.Cast<string>().ToArray();
    }

    public bool TryMatchValue(object value, MemberInfo member)
    {
        var matches = false;
        for (var i = 0; i < _values.Length; i++)
        {
            if (CompiledQueryMemberReader.IsPlannedValue(_values[i], value, _serializer))
            {
                _queryMembers[i] = member;
                matches = true;
            }
        }

        return matches;
    }

    public Action<NpgsqlParameter, object> BuildSetter()
    {
        return (parameter, query) =>
        {
            parameter.NpgsqlDbType = dbType;
            parameter.Value = inColumnForm(_values.Select((value, i) =>
                _queryMembers[i] is { } member ? CompiledQueryMemberReader.Read(member, query)! : value).ToArray());
        };
    }

    public string ParameterName { get; private set; } = "NONE";
}
