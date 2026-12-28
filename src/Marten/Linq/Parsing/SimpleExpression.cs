#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Linq.Members;
using Marten.Linq.Members.Dictionaries;
using Marten.Linq.Members.Unions;
using Marten.Linq.Members.ValueCollections;
using Marten.Linq.QueryHandlers;
using Marten.Linq.SqlGeneration.Filters;
using Weasel.Postgresql.SqlGeneration;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Linq.Parsing;


[UnconditionalSuppressMessage("Trimming", "IL2072",
    Justification = "Class-level: assigns the result of a reflective Type/MethodInfo lookup into a DAM-annotated target. Source types are preserved at the registration boundary.")]
internal class SimpleExpression: ExpressionVisitor
{
    private readonly Expression _expression;
    private readonly IQueryableMemberCollection _queryableMembers;

    public List<MemberInfo> Members = new();

    public SimpleExpression(IQueryableMemberCollection queryableMembers, Expression expression)
    {
        if (expression is LambdaExpression l) expression = l.Body;

        _expression = expression;
        _queryableMembers = queryableMembers;

        if (expression.TryToParseConstant(out var constant))
        {
            Constant = constant;
            HasConstant = true;
            return;
        }

        switch (expression)
        {
            case ConstantExpression c:
                Constant = c;
                HasConstant = true;
                break;

            case NewExpression n:
                Constant = n.ReduceToConstant();
                HasConstant = true;
                break;

            case ParameterExpression:
                if (queryableMembers is IValueCollectionMember collection)
                {
                    Member = collection.Element;
                    return;
                }

                break;
            default:
                try
                {
                    Visit(expression);
                }
                catch (BadLinqExpressionException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    throw Marten.Exceptions.MartenErrorReference.BadLinq($"Whoa pardner, Marten could not parse '{expression}' with the SimpleExpression construct", e);
                }
                break;
        }

        if (HasConstant)
        {
            Members.Clear();
        }
        else if (Comparable != null)
        {
            return;
        }
        else if (Member != null)
        {
            // What follows a dictionary indexer, x.Tags["a"].ToUpper(), belongs to the item it reads
            if (Members.Count > 0)
            {
                Member = ((IHasChildrenMembers)Member).MemberFor(Members.ToArray());
            }
        }
        else if (!FoundParameterAtStart)
        {
            HasConstant = true;
            Constant = _expression.ReduceToConstant();
            Members.Clear();
        }
        else
        {
            Member = queryableMembers.MemberFor(Members.ToArray());
        }
    }

    public override Expression Visit(Expression node)
    {
        return base.Visit(node);
    }

    // Pretend for right now that there's only one of all of these
    // obviously won't be true forever
    public ConstantExpression Constant { get; set; }
    public IQueryableMember Member { get; private set; }
    public IComparableMember Comparable { get; private set; }
    public bool FoundParameterAtStart { get; private set; }
    public List<ISqlFragment> Filters { get; } = new();

    public bool HasConstant { get; set; }

    private ISqlFragment compareConstants(SimpleExpression right, string op)
    {
        // Thanks JT. https://github.com/JasperFx/marten/issues/3027
        if (Constant.Value == null)
        {
            if (right.Constant.Value == null)
            {
                // NULL = NULL
                return op == "=" ? new LiteralTrue() : new LiteralFalse();
            }

            return op == "=" ? new LiteralFalse() : new LiteralTrue();
        }

        if (right.Constant.Value == null)
        {
            return op == "=" ? new LiteralFalse() : new LiteralTrue();
        }

        return new ComparisonFilter(new CommandParameter(Constant.Value), new CommandParameter(right.Constant.Value), op);
    }

    public ISqlFragment CompareTo(SimpleExpression right, string op)
    {
        // See GH-2895
        if (Constant != null)
        {
            if (right.Constant != null)
            {
                return compareConstants(right, op);
            }

            return right.CompareTo(this, ComparisonFilter.OppositeOperators[op]);
        }

        Comparable ??= Member as IComparableMember;
        if (Comparable != null && right.Constant != null)
        {
            return Comparable.CreateComparison(op, right.Constant);
        }

        if (Member == null)
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq(
                $"Unsupported binary value expression in a Where() clause. {_expression} {op} {right._expression}");
        }

        if (right.Constant != null && Member is IComparableMember comparableMember)
        {
            return comparableMember.CreateComparison(op, right.Constant);
        }

        if (right.Member != null)
        {
            // TODO -- this will need to evaluate extra methods in the comparison. Looking for StringProp.ToLower() == "foo"
            // See https://github.com/JasperFx/marten/issues/2707
            return new MemberComparisonFilter(Member, right.Member, op);
        }

        if (right.HasConstant)
        {
            if (op == "=")
            {
                return new IsNullFilter(Member);
            }

            if (op == "!=")
            {
                return new IsNotNullFilter(Member);
            }
        }


        throw Marten.Exceptions.MartenErrorReference.BadLinq("Unsupported binary value expression in a Where() clause");
    }




    protected override Expression VisitBinary(BinaryExpression node)
    {


        switch (node.NodeType)
        {
            case ExpressionType.Modulo:
                Comparable = new ModuloOperator(node, _queryableMembers);
                return null;

            case ExpressionType.ArrayIndex:
                var index = (int)node.Right.ReduceToConstant().Value;
                Members.Insert(0, new ArrayIndexMember(index));

                // #5949: visit only the array. base.VisitBinary() also rebuilt this node from what its children
                // returned, and every visit here returns null, so a jagged `x.Grid[1][0]` threw
                // ArgumentNullException ('array') out of Expression.ArrayIndex(). The index is consumed above.
                Visit(node.Left);
                return null;

            case ExpressionType.Equal:
                var left = new SimpleExpression(_queryableMembers, node.Left);
                var right = new SimpleExpression(_queryableMembers, node.Right);
                var filter = left.CompareTo(right, "=");
                Filters.Add(filter);

                return null;

            // GH-3116
            case ExpressionType.Add:
                Constant = node.ReduceToConstant();
                HasConstant = true;

                return null;

            default:
                throw Marten.Exceptions.MartenErrorReference.BadLinq(
                    $"Unsupported nested operator '{node.NodeType}' as an operand in a binary expression");
        }
    }

    protected override Expression VisitUnary(UnaryExpression node)
    {
        switch (node.NodeType)
        {
            case ExpressionType.Not:
                var simple = new SimpleExpression(_queryableMembers, node.Operand);
                if (simple.Member is IComparableMember cm)
                {
                    Comparable = new NotMember(cm);
                }

                return null;

            case ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs
                when UnionMembers.CaseCastFor(node) is { } cast:
                // #5735: (Card)x.Payment.Value or x.Payment.Value as Card names the case it reads
                Members.Insert(0, cast);
                Visit(node.Operand);
                return null;

            case ExpressionType.Convert:
                if (node.Operand is ConstantExpression c)
                {
                    HasConstant = true;
                    Constant = c;
                }

                if (node.Operand is NewExpression)
                {
                    HasConstant = true;
                    Constant = Expression.Constant(node.Operand.Value());
                }
                else
                {
                    Visit(node.Operand);
                }


                return null;

            case ExpressionType.ArrayLength:
                Visit(node.Operand);
                Members.Add(LinqConstants.ArrayLength);

                return null;
        }

        throw Marten.Exceptions.MartenErrorReference.BadLinq($"Marten can not (yet) support the Linq expression '{node}'");
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        // Cannot use TryParseConstant
        if (node.IsCompilableExpression())
        {
            Constant = _expression.ReduceToConstant();
            HasConstant = true;
            return null;
        }

        Members.Insert(0, node.Member);

        if (node.Expression is ParameterExpression)
        {
            FoundParameterAtStart = true;

            // Gotta keep visiting to get at possible ! operators
            Visit(node.Expression);
            return null;
        }

        Visit(node.Expression);
        return null;
    }

    protected override Expression VisitParameter(ParameterExpression node)
    {
        FoundParameterAtStart = true;
        return base.VisitParameter(node);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.Object == null &&
            node.Method.DeclaringType == typeof(string) &&
            node.Method.Name == "Compare" &&
            node.Arguments.Count == 2 &&
            node.Method.IsStatic)
        {
            var leftArg = new SimpleExpression(_queryableMembers, node.Arguments[0]);
            var rightArg = new SimpleExpression(_queryableMembers, node.Arguments[1]);
            Comparable = new StringCompareComparable(leftArg, rightArg);
            return null;
        }

        if (node.Object != null &&
            node.Method.Name == "CompareTo" &&
            node.Arguments.Count == 1 &&
            node.Method.ReturnType == typeof(int))
        {
            var left = new SimpleExpression(_queryableMembers, node.Object);
            var right = new SimpleExpression(_queryableMembers, node.Arguments[0]);

            Comparable = new CompareToComparable(left, right);
            return null;
        }

        if (node.Object == null && node.Arguments.FirstOrDefault() is not MemberExpression)
        {
            // It's a method of a static, so this has to be a constant
            HasConstant = true;
            Constant = _expression.ReduceToConstant();
            return null;
        }

        if (node.Method.Name == "Count" && node.Method.DeclaringType == typeof(Enumerable))
        {
            if (node.Arguments.Count == 1)
            {
                Members.Insert(0, LinqConstants.ArrayLength);

                // #6504: MemberFinder drops an indexer, x.Children[0].Tags.Count()
                if (node.Arguments[0].HasIndexer())
                {
                    Visit(node.Arguments[0]);
                    return null;
                }

                // 9.0 (#4390): pooled MemberFinder via thread-static; see MemberFinder.Rent/Return.
                var finder = MemberFinder.Rent();
                try
                {
                    finder.Visit(node.Arguments[0]);

                    FoundParameterAtStart = finder.FoundParameterAtFront;
                    Members = finder.Members.Concat(Members).ToList();
                }
                finally
                {
                    MemberFinder.Return(finder);
                }
                return null;
            }

            var collection = _queryableMembers.CollectionFor<ICollectionMember>(node.Arguments[0]);

            Comparable = collection.ParseComparableForCount(node.Arguments.Last());
            return null;
        }

        if (node.Method.DeclaringType == typeof(Enumerable) &&
            node.Method.Name is "Sum" or "Min" or "Max" or "Average")
        {
            if (_queryableMembers.MemberFor(node.Arguments[0]) is IAggregateableCollection aggregateable)
            {
                Comparable = aggregateable.ParseComparableForAggregate(node.Method.Name,
                    node.Arguments.Count == 2 ? node.Arguments[1] : null);
                return null;
            }

            throw Marten.Exceptions.MartenErrorReference.BadLinq(
                $"Marten cannot translate the {node.Method.Name}() aggregate over this collection: '{node}'");
        }

        if (node.Method.Name == "get_Item" && node.Object != null && node.Arguments.Count == 1 &&
            node.Arguments[0].Type == typeof(int) &&
            !node.Method.DeclaringType.IsDictionaryType())
        {
            var listIndex = (int)node.Arguments[0].ReduceToConstant().Value!;
            Members.Insert(0, new ArrayIndexMember(listIndex));

            Visit(node.Object);
            return null;
        }

        if (node.Method.DeclaringType == typeof(Enumerable) && node.Method.Name == "ElementAt" &&
            node.Arguments.Count == 2 && node.Arguments[1].Type == typeof(int))
        {
            var elementIndex = (int)node.Arguments[1].ReduceToConstant().Value!;
            Members.Insert(0, new ArrayIndexMember(elementIndex));

            Visit(node.Arguments[0]);
            return null;
        }

        if (node.IsDictionaryIndexer())
        {
            var dictMember = _queryableMembers.CollectionFor<IDictionaryMember>(node.Object);
            var key = node.Arguments[0].Value();
            Member = dictMember.MemberForKey(key);
            return null;
        }

        if (node.Object == null)
        {
            HasConstant = true;
            Constant = node.ReduceToConstant();
            return null;
        }

        Members.Insert(0, node.Method);

        foreach (var argument in node.Arguments) Visit(argument);

        if (node.Object != null)
        {
            Visit(node.Object);
        }

        return null;
    }

    public ISqlFragment FindValueFragment()
    {
        if (Member != null)
        {
            return Member;
        }

        if (HasConstant)
        {
            return new CommandParameter(Constant.Value);
        }

        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            $"Simple expression '{_expression}' does not refer to either a simple queryable member or a constant value");
    }
}
