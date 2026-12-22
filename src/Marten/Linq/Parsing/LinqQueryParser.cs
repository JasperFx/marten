#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Linq.Parsing.Operators;

namespace Marten.Linq.Parsing;

internal partial class LinqQueryParser: ExpressionVisitor, ILinqQuery
{
    // TODO -- inject somehow later. See https://github.com/JasperFx/marten/issues/2709
    private static readonly OperatorLibrary _operators = new();
    private readonly List<CollectionUsage> _collectionUsages = new();

    private readonly MartenLinqQueryProvider _provider;


    private bool _hasParsedIncludes;

    public LinqQueryParser(MartenLinqQueryProvider provider, IStorageSession session,
        Expression expression, SingleValueMode? valueMode = null)
    {
        ValueMode = valueMode;
        _provider = provider;
        Session = session;

        // #5910: Join / LeftJoin / RightJoin become the GroupJoin + SelectMany form parsed below
        Visit(JoinOperatorRewriter.Rewrite(expression));
    }

    public SingleValueMode? ValueMode { get; }

    public IStorageSession Session { get; }

    public CollectionUsage CollectionUsageFor(MethodCallExpression expression)
    {
        var argument = expression.Arguments.First();
        return CollectionUsageForArgument(argument);
    }

    public CollectionUsage CollectionUsageForArgument(Expression argument)
    {
        var elementType = argument.Type.GetGenericArguments()[0];
        if (CurrentUsage == null || CurrentUsage.ElementType != elementType)
        {
            CurrentUsage = new CollectionUsage(((IMartenSession)Session).Options, elementType);
            _collectionUsages.Insert(0, CurrentUsage);

            return CurrentUsage;
        }

        return CurrentUsage;
    }

    public CollectionUsage StartNewCollectionUsageFor(MethodCallExpression expression)
    {
        var elementType = expression.Arguments[0].Type.GetGenericArguments()[0];
        CurrentUsage = new CollectionUsage(((IMartenSession)Session).Options, elementType);
        _collectionUsages.Insert(0, CurrentUsage);

        return CurrentUsage;
    }

    public CollectionUsage CollectionUsageFor(Type elementType)
    {
        if (CurrentUsage == null || CurrentUsage.ElementType != elementType)
        {
            CurrentUsage = new CollectionUsage(((IMartenSession)Session).Options, elementType);
            _collectionUsages.Insert(0, CurrentUsage);

            return CurrentUsage;
        }

        return CurrentUsage;
    }

    public CollectionUsage CurrentUsage { get; private set; }

    /// <summary>
    ///     marten#6386: the usage a <c>Take()</c> or <c>Skip()</c> pages. Operators arrive outermost first, so anything
    ///     already on the current usage was written after the paging and applies to the page. Those stay where they
    ///     are, marked <see cref="CollectionUsage.AppliesToPage" />, and the paging and everything before it start a
    ///     new usage that is compiled to a CTE of the page.
    /// </summary>
    internal CollectionUsage UsageForPaging(MethodCallExpression expression)
    {
        var usage = CollectionUsageFor(expression);
        var index = _collectionUsages.IndexOf(usage);
        var downstream = index >= 0 && index + 1 < _collectionUsages.Count ? _collectionUsages[index + 1] : null;

        if (!usage.HasOperatorsThatApplyToAPage(downstream))
        {
            return usage;
        }

        usage.AppliesToPage = true;
        return StartNewCollectionUsageFor(expression);
    }

    public IEnumerable<Type> DocumentTypes()
    {
        if (_collectionUsages.Any())
        {
            yield return _collectionUsages[0].ElementType;

            foreach (var collectionUsage in _collectionUsages)
            {
                foreach (var include in collectionUsage.Includes)
                {
                    yield return include.DocumentType;
                }

                if (collectionUsage.GroupJoinData != null)
                {
                    yield return collectionUsage.GroupJoinData.InnerElementType;
                }
            }
        }
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (_operators.TryFind(node.Method.Name, out var op))
        {
            op.Apply(this, node);

            // Do NOT visit deep into the inner expression of a WHERE or ORDER BY
            return Visit(node.Arguments[0]);
        }

        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            $"Marten does not (yet) support Linq operator '{node.Method.Name}'.{LinqRefusals.EscapeHatches}");
    }
}
