#nullable enable
using System.Linq.Expressions;
using Marten.Linq.Members;
using Marten.Linq.SqlGeneration.Filters;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Parsing.Methods.Strings;

internal class StringIsNullOrWhiteSpace: IMethodCallParser
{
    public bool Matches(MethodCallExpression expression)
    {
        return expression.Method.Name == nameof(string.IsNullOrWhiteSpace)
               && expression.Method.DeclaringType == typeof(string);
    }

    public ISqlFragment Parse(IQueryableMemberCollection memberCollection, IReadOnlyStoreOptions options,
        MethodCallExpression expression)
    {
        var locator = memberCollection.MemberFor(expression.Arguments[0]).RawLocator;

        // trim() only strips spaces, so match tabs, line breaks and other whitespace with \s
        return new LocatorFragment($@"({locator} IS NULL OR {locator} ~ '^\s*$')");
    }
}
