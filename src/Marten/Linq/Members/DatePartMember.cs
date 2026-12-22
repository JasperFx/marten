#nullable enable
using System.Linq.Expressions;
using System.Reflection;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Members;

/// <summary>
///     marten#6390: a date part of a <see cref="System.DateTime" />, <see cref="System.DateTimeOffset" />,
///     <see cref="System.DateOnly" /> or <see cref="System.TimeOnly" /> member (<c>Year</c>, <c>Month</c>, <c>Day</c>,
///     <c>Hour</c>, <c>Minute</c>, <c>Second</c>) as PostgreSQL's <c>extract()</c> over the value's wall clock time. A
///     <see cref="System.DateTimeOffset" /> is read at its own offset, as .NET reports its parts: its text is cast to
///     <c>timestamp without time zone</c>, which ignores the offset, rather than to the UTC instant.
/// </summary>
internal class DatePartMember: QueryableMember, IComparableMember
{
    private DatePartMember(IQueryableMember parent, string name, string wallClock): base(parent, name, typeof(int))
    {
        var part = name.ToLowerInvariant();

        // extract(second ...) carries the fraction, which .NET's Second does not
        RawLocator = TypedLocator = part == "second"
            ? $"floor(extract(second from {wallClock}))::integer"
            : $"extract({part} from {wallClock})::integer";
    }

    public override ISqlFragment CreateComparison(string op, ConstantExpression constant)
    {
        return new ComparisonFilter(this, new CommandParameter(constant), op);
    }

    internal static readonly string[] DateParts = ["Year", "Month", "Day"];
    internal static readonly string[] TimeParts = ["Hour", "Minute", "Second"];
    internal static readonly string[] DateAndTimeParts = [..DateParts, ..TimeParts];

    /// <summary>The part named by <paramref name="member" />, when it is one of <paramref name="parts" />.</summary>
    internal static bool TryFind(IQueryableMember parent, MemberInfo member, string wallClock, string[] parts,
        out IQueryableMember? part)
    {
        part = null;
        if (member is not PropertyInfo) return false;

        foreach (var name in parts)
        {
            if (name == member.Name)
            {
                part = new DatePartMember(parent, name, wallClock);
                return true;
            }
        }

        return false;
    }
}
