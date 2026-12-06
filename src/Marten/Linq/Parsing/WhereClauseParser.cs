using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using JasperFx.Core;
using Marten.Exceptions;
using Marten.Linq.Members;
using Marten.Linq.Members.Unions;
using Marten.Linq.Members.ValueCollections;
using Marten.Linq.SqlGeneration.Filters;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Parsing;

public class WhereClauseParser: ExpressionVisitor
{
    private static readonly Dictionary<ExpressionType, string> _operators = new()
    {
        { ExpressionType.Equal, "=" },
        { ExpressionType.NotEqual, "!=" },
        { ExpressionType.GreaterThan, ">" },
        { ExpressionType.GreaterThanOrEqual, ">=" },
        { ExpressionType.LessThan, "<" },
        { ExpressionType.LessThanOrEqual, "<=" }
    };

    private readonly IQueryableMemberCollection _members;


    private readonly StoreOptions _options;
    private IWhereFragmentHolder _holder;

    public WhereClauseParser(StoreOptions options, IQueryableMemberCollection members,
        IWhereFragmentHolder holder)
    {
        _options = options;
        _members = members;
        _holder = holder;
    }

    public override Expression Visit(Expression? node)
    {
        return base.Visit(node);
    }

    protected override Expression VisitLambda<T>(Expression<T> node)
    {
        return node.Body == null ? null : Visit(node.Body);
    }

    protected override Expression VisitInvocation(InvocationExpression node)
    {
        return node.Expression == null ? null : Visit(node.Expression);
    }

    protected override Expression VisitConstant(ConstantExpression node)
    {
        var value = node.Value;
        if (value is bool b)
        {
            ISqlFragment filter = b ? new LiteralTrue() : new LiteralFalse();
            _holder.Register(filter);
        }

        return null;
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        if (node.Type == typeof(bool))
        {
            // Check if it's a literal field. See https://github.com/JasperFx/marten/issues/2850
            if (node.TryToParseConstant(out var constant))
            {
                _holder.Register(constant.Value.Equals(true) ? new WhereFragment("true") : new WhereFragment("false"));
                return null;
            }

            // #5949: x.Children[0].IsActive reads an element by position, which MemberFinder cannot follow
            registerIsTrue(node.HasElementIndex() ? _members.MemberForIndexedChain(node) : _members.MemberFor(node));
            return null;
        }

        return base.VisitMember(node);
    }

    protected override Expression VisitParameter(ParameterExpression node)
    {
        // #5949: Any(f => f) over a bool[] or List<bool>, where the element itself is the predicate. Nothing was
        // registered for it, and the empty filter threw NullReferenceException when the SQL was written.
        if (node.Type == typeof(bool) && _members is IValueCollectionMember { Element: IComparableMember element })
        {
            _holder.Register(element.CreateComparison("=", Expression.Constant(true)));
            return null;
        }

        return base.VisitParameter(node);
    }

    private void registerIsTrue(IQueryableMember field)
    {
        if (field is IBooleanMember b)
        {
            _holder.Register(b.BuildIsTrueFragment());
        }
        else
        {
            _holder.Register(new BooleanFieldIsTrue(field));
        }
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        // #5943: a call that reads no lambda parameter, `Lookup.Names.Contains("a")`, is a value like any
        // other. Handed to a method parser, the static or captured collection was taken for a member of the
        // document.
        if (node.Type == typeof(bool) && node.IsClosedValue())
        {
            _holder.Register(true.Equals(node.ReduceToConstant().Value) ? new LiteralTrue() : new LiteralFalse());
            return null;
        }

        // #5949: a bool element read by position, Where(x => x.Flags[1]) over a List<bool>
        if (node.Type == typeof(bool) && node.IsElementIndexer())
        {
            registerIsTrue(_members.MemberForIndexedChain(node));
            return null;
        }

        var parser = _options.Linq.FindMethodParser(node);
        if (parser == null)
        {
            throw new NotSupportedException(
                $"Marten does not (yet) support Linq queries using the {node.Method.DeclaringType.FullName}.{node.Method.Name}() method.{LinqRefusals.EscapeHatches}");
        }

        var fragment = parser.Parse(_members, _options, node);
        _holder.Register(fragment);

        return null;
    }

    protected override Expression VisitBinary(BinaryExpression node)
    {
        if (_operators.TryGetValue(node.NodeType, out var op))
        {
            // This garbage is brought to you by oData
            if (op == "=" && node is { Left: BinaryExpression binary, Right: ConstantExpression c } &&
                (c.Type == typeof(bool) || c.Type == typeof(bool?)))
            {
                if (true.Equals(c.Value))
                {
                    return VisitBinary(binary);
                }
            }

            var left = new SimpleExpression(_members, node.Left);
            var right = new SimpleExpression(_members, node.Right);

            var fragment = left.CompareTo(right, op);

            // #5735: a comparison on a member of a union case only matches rows holding that case
            fragment = UnionMembers.GuardComparison(fragment, left.Member, right.Member);

            _holder.Register(fragment);

            return null;
        }

        switch (node.NodeType)
        {
            // #5949: a bool element read by position, Where(x => x.Flags[1]) or Where(x => x.Grid[0][1] ...)
            case ExpressionType.ArrayIndex when node.Type == typeof(bool):
                registerIsTrue(_members.MemberForIndexedChain(node));
                break;

            case ExpressionType.AndAlso:
                buildCompoundWhereFragment(node, "and");
                break;

            case ExpressionType.OrElse:
                buildCompoundWhereFragment(node, "or");
                break;

            default:
                throw Marten.Exceptions.MartenErrorReference.BadLinq(
                    $"Unsupported expression type '{node.NodeType}' in binary expression");
        }


        return null;
    }

    private void buildCompoundWhereFragment(BinaryExpression node, string separator)
    {
        var original = _holder;
        if (_holder is CompoundWhereFragment c && c.Separator.EqualsIgnoreCase(separator))
        {
            Visit(node.Left);
            _holder = original;
            Visit(node.Right);
            _holder = original;
        }
        else
        {
            var compound = CompoundWhereFragment.For(separator);
            _holder.Register(compound);

            _holder = compound;

            Visit(node.Left);

            _holder = compound;

            Visit(node.Right);

            _holder = original;
        }
    }

    protected override Expression VisitTypeBinary(TypeBinaryExpression node)
    {
        // #5735: x.Payment.Value is Card, the type test over a C# union member
        if (node.NodeType == ExpressionType.TypeIs && UnionMembers.IsUnionValue(node.Expression) &&
            _members.MemberFor(node.Expression) is UnionValueMember value)
        {
            _holder.Register(new WhereFragment(value.Union.TypeTest(node.TypeOperand, node.ToString())));
            return null;
        }

        return base.VisitTypeBinary(node);
    }

    protected override Expression VisitUnary(UnaryExpression node)
    {
        if (node.NodeType == ExpressionType.Not)
        {
            var original = _holder;

            if (original is IReversibleWhereFragment r)
            {
                _holder.Register(r.Reverse());
                return Visit(node.Operand);
            }

            _holder = new NotWhereFragment(original);
            var returnValue = Visit(node.Operand);

            _holder = original;

            return returnValue;
        }
        else if (node.NodeType == ExpressionType.OrElse)
        {
            Debug.WriteLine(node);
        }

        return null;
    }
}
