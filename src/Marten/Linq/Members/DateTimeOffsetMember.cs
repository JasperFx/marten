#nullable enable
using System;
using System.Linq.Expressions;
using System.Reflection;
using Marten.Linq.Parsing;
using Marten.Linq.SqlGeneration.Filters;
using Marten.Util;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Members;

public class DateTimeOffsetMember: QueryableMember, IComparableMember
{
    public DateTimeOffsetMember(StoreOptions options, IQueryableMember parent, Casing casing, MemberInfo member): base(
        parent, casing, member)
    {
        TypedLocator = $"{options.DatabaseSchemaName}.mt_immutable_timestamptz({RawLocator})";

        // marten#6390: the wall clock time at the value's own offset, which is what .NET's Year, Hour, ... report
        _wallClock = $"{options.DatabaseSchemaName}.mt_immutable_timestamp({RawLocator})";
    }

    private readonly string _wallClock;

    public override IQueryableMember FindMember(MemberInfo member)
    {
        return DatePartMember.TryFind(this, member, _wallClock, DatePartMember.DateAndTimeParts, out var part)
            ? part!
            : base.FindMember(member);
    }

    public override string SelectorForDuplication(string pgType)
    {
        return TypedLocator.RemoveTableAlias("d");
    }

    public override ISqlFragment CreateComparison(string op, ConstantExpression constant)
    {
        var unwrappedValue = constant.UnwrapValue();
        if (unwrappedValue == null)
        {
            return op == "=" ? new IsNullFilter(this) : new IsNotNullFilter(this);
        }

        var value = (DateTimeOffset)unwrappedValue;

        var def = new CommandParameter(value.ToUniversalTime());
        return new MemberComparisonFilter(this, def, op);
    }
}
