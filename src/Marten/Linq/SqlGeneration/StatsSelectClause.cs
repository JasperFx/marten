#nullable enable
using System;
using System.Linq;
using JasperFx.Core;
using Marten.Internal;
using Marten.Linq.QueryHandlers;
using Marten.Linq.Selectors;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.SqlGeneration;

internal interface IStatsSelectClause
{
    // #5653: settable so an include's temp table can put the id column back into the wrapped
    // clause. The statistics column is read back at Inner.SelectFields().Length, so swapping
    // Inner for one that selects more columns moves that index along with it.
    ISelectClause Inner { get; set; }

    /// <summary>
    ///     marten#6405: read the count the source already carries in its <see cref="LinqConstants.StatsColumnName" />
    ///     column instead of counting the rows here. Set over the CTE of a page, whose count is what the page was cut
    ///     from, when nothing after the page pages again.
    /// </summary>
    bool ReadsTheCountOfItsSource { get; set; }
}

internal class StatsSelectClause<T>: ISelectClause, IModifyableFromObject, IStatsSelectClause, ISelectFieldsFragment
    where T : notnull
{
    private QueryStatistics _statistics;

    public StatsSelectClause(ISelectClause inner, QueryStatistics statistics)
    {
        Inner = inner;
        _statistics = statistics;
        FromObject = Inner.FromObject;
    }

    public ISelectClause Inner { get; set; }

    public bool ReadsTheCountOfItsSource { get; set; }

    private string statsColumn => ReadsTheCountOfItsSource
        ? $"d.{LinqConstants.StatsColumnName}"
        : LinqConstants.StatsColumn;

    public Type SelectedType => Inner.SelectedType;

    public string FromObject { get; set; }

    public void Apply(ICommandBuilder sql)
    {
        sql.Append("select ");
        ApplySelectFields(sql);
        sql.Append(" from ");
        sql.Append(FromObject);
        sql.Append(" as d");
    }

    public void ApplySelectFields(ICommandBuilder sql)
    {
        Inner.ApplySelectFields(sql);
        sql.Append(", ");
        sql.Append(statsColumn);
    }

    public string[] SelectFields()
    {
        return Inner.SelectFields().Concat(new[] { statsColumn }).ToArray();
    }

    public ISelector BuildSelector(IStorageSession session)
    {
        return Inner.BuildSelector(session);
    }

    public IQueryHandler<TResult> BuildHandler<TResult>(IStorageSession session, ISqlFragment topStatement,
        ISqlFragment currentStatement) where TResult: notnull
    {
        var selector = (ISelector<T>)Inner.BuildSelector(session);

        var handler =
            new ListWithStatsQueryHandler<T>(Inner.SelectFields().Length, topStatement, selector, _statistics);

        if (handler is IQueryHandler<TResult> h)
        {
            return h;
        }

        throw new NotSupportedException("QueryStatistics queries are only supported for enumerable results");
    }

    public ISelectClause UseStatistics(QueryStatistics statistics)
    {
        _statistics = statistics;
        return this;
    }
}
