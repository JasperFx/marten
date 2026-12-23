#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Marten.Linq.Parsing;

namespace Marten.Linq;

public partial class CollectionUsage
{
    private readonly StoreOptions _options;


    private int? _limit;

    private int? _offset;

    public CollectionUsage(StoreOptions options, Type elementType)
    {
        _options = options;
        ElementType = elementType;
    }

    public Type ElementType { get; }
    internal StoreOptions Options => _options;

    public SingleValueMode? SingleValueMode { get; set; }
    public bool IsAny { get; set; }
    public bool IsDistinct { get; set; }
    public CollectionUsage Inner { get; internal set; } = null!;
    public Expression SelectMany { get; set; } = null!;
    public MethodCallExpression? SelectManyCallExpression { get; set; }

    /// <summary>
    ///     marten#6390: the result selector of <c>SelectMany(collection, (x, c) =&gt; ...)</c> over a collection the
    ///     documents hold. <see cref="SelectMany" /> is the collection selector then. Null for a plain SelectMany() and
    ///     for the GroupJoin + SelectMany form of a join, which keeps its own result selector.
    /// </summary>
    public LambdaExpression? SelectManyResultSelector { get; set; }
    public GroupJoinData? GroupJoinData { get; set; }
    public GroupByData? GroupByData { get; set; }


    /// <summary>
    ///     marten#6386: this usage holds operators written after a <c>Take()</c>/<c>Skip()</c>, which apply to the page
    ///     its upstream usage selects rather than to the whole query. The page is compiled to a CTE first, and this
    ///     usage is compiled over it.
    /// </summary>
    internal bool AppliesToPage { get; set; }

    /// <summary>
    ///     marten#6386: does a <c>Take()</c>/<c>Skip()</c> parsed now (operators arrive outermost first) have operators
    ///     after it that read its page -- a filter, an ordering, a Distinct or a predicate terminator? A Distinct()
    ///     after a projection of the page counts too.
    /// </summary>
    internal bool HasOperatorsThatApplyToAPage(CollectionUsage? downstream)
    {
        if (WhereExpressions.Count > 0 || OrderingExpressions.Count > 0 || IsDistinct || DistinctByExpression != null)
        {
            return true;
        }

        return SelectExpression != null && downstream != null &&
               (downstream.IsDistinct || downstream.DistinctByExpression != null);
    }

    public void WriteLimit(int limit)
    {
        _limit ??= limit; // don't overwrite
    }

    public void WriteOffset(int offset)
    {
        _offset ??= offset; // don't overwrite
    }
}
