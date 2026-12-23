#nullable enable
using System.Linq;
using System.Linq.Expressions;

namespace Marten.Linq.Parsing.Operators;

public class SelectManyOperator: LinqOperator
{
    public SelectManyOperator(): base("SelectMany")
    {
    }

    public override void Apply(ILinqQuery query, MethodCallExpression expression)
    {
        var usage = query.StartNewCollectionUsageFor(expression);
        usage.SelectMany = expression.Arguments.Last();

        // marten#6390: SelectMany(x => x.Children, (x, c) => ...) over a collection the documents hold. The last
        // argument is the result selector; the collection is the one before it.
        if (expression.Arguments.Count == 3 &&
            expression.Arguments[0] is not MethodCallExpression { Method.Name: "GroupJoin" } &&
            unwrap(expression.Arguments[2]) is LambdaExpression { Parameters.Count: 2 } resultSelector)
        {
            usage.SelectMany = expression.Arguments[1];
            usage.SelectManyResultSelector = resultSelector;
        }

        // If this SelectMany flattens a GroupJoin, store the full expression
        // so that GroupJoinOperator / CompileGroupJoin can access the collection selector
        // (needed to detect DefaultIfEmpty for LEFT JOIN)
        if (expression.Arguments[0] is MethodCallExpression source &&
            source.Method.Name == "GroupJoin")
        {
            usage.SelectManyCallExpression = expression;
        }
    }

    private static Expression unwrap(Expression expression)
    {
        return expression is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : expression;
    }
}
