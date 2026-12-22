#nullable enable
using System.Linq;
using System.Linq.Expressions;
using JasperFx.Core.Reflection;

namespace Marten.Linq.Parsing.Operators;

public class SkipOperator: LinqOperator
{
    public SkipOperator(): base("Skip")
    {
    }

    public override void Apply(ILinqQuery query, MethodCallExpression expression)
    {
        // marten#6386: operators after the paging apply to the page
        var usage = query is LinqQueryParser parser
            ? parser.UsageForPaging(expression)
            : query.CollectionUsageFor(expression);
        usage.WriteOffset(expression.Arguments.Last().Value().As<int>());
    }
}
