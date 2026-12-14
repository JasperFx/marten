#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Internal;
using Marten.Internal.Sessions;
using Marten.Linq.Includes;
using Marten.Linq.Parsing;
using Marten.Linq.QueryHandlers;
using Marten.Linq.SqlGeneration;
using Marten.Services;
using Npgsql;
using Weasel.Postgresql;

namespace Marten.Linq;

internal interface IMartenLinqQueryable
{
    MartenLinqQueryProvider MartenProvider { get; }
    QuerySession Session { get; }

    Expression Expression { get; }
    LinqQueryParser BuildLinqParser();
}

internal class MartenLinqQueryable<T> : IOrderedQueryable<T>, IMartenQueryable<T>, IMartenLinqQueryable where T : notnull
{
    public MartenLinqQueryable(QuerySession session, MartenLinqQueryProvider provider, Expression expression)
    {
        // #5328: the LINQ pipeline resolves document storage from CollectionUsage.ElementType,
        // i.e. a runtime Type. This is the generic entry point every LINQ query passes through,
        // so it is where the closed instantiation is proven to exist for Native AOT.
        DocumentStorageResolvers.Register<T>();

        // #5624: and T here is not only the document type. Queryable.Select<TSource, TResult>()
        // asks the provider for CreateQuery<TResult>(), so a projection -- anonymous type,
        // named DTO, a collection member, the element type of a SelectMany -- arrives as the T
        // of its own MartenLinqQueryable. The select clauses the parser closes over
        // selectExpression.Type get their closed instantiations from right here.
        SelectClauseResolvers.Register<T>();

        Provider = provider;
        Session = session;
        MartenProvider = provider;
        Expression = expression;
    }

    public MartenLinqQueryable(QuerySession session)
    {
        DocumentStorageResolvers.Register<T>();
        SelectClauseResolvers.Register<T>();

        Session = session;
        MartenProvider = new MartenLinqQueryProvider(session, typeof(T));
        Provider = MartenProvider;
        Expression = Expression.Constant(this);
    }

    public MartenLinqQueryable(QuerySession session, Expression expression): this(session,
        new MartenLinqQueryProvider(session, typeof(T)), expression)
    {
    }

    public QueryStatistics Statistics
    {
        get => MartenProvider.Statistics;
        set => MartenProvider.Statistics = value;
    }

    public MartenLinqQueryProvider MartenProvider { get; }

    public QuerySession Session { get; }

    public LinqQueryParser BuildLinqParser()
    {
        return new LinqQueryParser(MartenProvider, Session, Expression);
    }

    public IMartenQueryable<T> Include<TInclude>(Expression<Func<T, object>> idSource, Action<TInclude> callback)
        where TInclude : notnull
    {
        return Include(callback).On(idSource);
    }

    public IMartenQueryable<T> Include<TInclude>(Expression<Func<T, object>> idSource, IList<TInclude> list)
        where TInclude : notnull
    {
        return Include(list).On(idSource);
    }

    public IMartenQueryable<T> Include<TInclude>(Expression<Func<T, object>> idSource, IList<TInclude> list,
        Expression<Func<TInclude, bool>> filter) where TInclude : notnull
    {
        return Include(list).On(idSource, filter);
    }

    public IMartenQueryable<T> Include<TInclude>(Expression<Func<T, object>> idSource, Action<TInclude> callback, Expression<Func<TInclude, bool>> filter) where TInclude : notnull
    {
        return Include(callback).On(idSource, filter);
    }

    public IMartenQueryable<T> Include<TInclude, TKey>(Expression<Func<T, object>> idSource,
        IDictionary<TKey, TInclude> dictionary) where TInclude : notnull where TKey : notnull
    {
        return Include(dictionary).On(idSource);
    }

    public IMartenQueryable<T> Include<TInclude, TKey>(Expression<Func<T, object>> idSource, IDictionary<TKey, TInclude> dictionary, Expression<Func<TInclude, bool>> filter) where TInclude : notnull where TKey : notnull
    {
        return Include(dictionary).On(idSource, filter);
    }

    public IMartenQueryableIncludeBuilder<T, TInclude> Include<TInclude>(Action<TInclude> callback) where TInclude : notnull
    {
        return new MartenQueryableIncludeBuilder<T, TInclude>(this, callback);
    }

    public IMartenQueryableIncludeBuilder<T, TInclude> Include<TInclude>(IList<TInclude> list) where TInclude : notnull
    {
        return new MartenQueryableIncludeBuilder<T, TInclude>(this, list.Add);
    }

    public IMartenQueryableIncludeBuilder<T, TKey, TInclude> Include<TKey, TInclude>(IDictionary<TKey, TInclude> dictionary) where TKey : notnull where TInclude : notnull
    {
        return new MartenQueryableIncludeBuilder<T, TKey, TInclude>(this, dictionary);
    }

    public IMartenQueryableIncludeBuilder<T, TKey, TInclude> Include<TKey, TInclude>(IDictionary<TKey, IList<TInclude>> dictionary) where TKey : notnull where TInclude : notnull
    {
        return new MartenQueryableIncludeBuilder<T, TKey, TInclude>(this, dictionary);
    }

    public IMartenQueryableIncludeBuilder<T, TKey, TInclude> Include<TKey, TInclude>(IDictionary<TKey, List<TInclude>> dictionary) where TKey : notnull where TInclude : notnull
    {
        return new MartenQueryableIncludeBuilder<T, TKey, TInclude>(this, dictionary);
    }

    public IMartenQueryable<T> WhereSub<TSub>(Expression<Func<TSub, bool>> predicate) where TSub : T =>
        (IMartenQueryable<T>)this.Where(
            Expression.Lambda<Func<T, bool>>(predicate.Body, Expression.Parameter(typeof(T), "x"))
        );

    // #5861: ToList(), ToArray(), ToDictionary(), foreach and every other materializing operator end up here.
    public IEnumerator<T> GetEnumerator()
    {
        throw SynchronousLinqRefusal.ForEnumeration();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        throw SynchronousLinqRefusal.ForEnumeration();
    }

    public Type ElementType => typeof(T);
    public IQueryProvider Provider { get; }
    public Expression Expression { get; }

    internal IQueryHandler<IReadOnlyList<T>> BuilderListHandler()
    {
        var builder = new LinqQueryParser(MartenProvider, Session, Expression);
        return builder.BuildListHandler<T>();
    }

    public async Task<IReadOnlyList<TResult>> ToListAsync<TResult>(CancellationToken token)
    {
        var builder = new LinqQueryParser(MartenProvider, Session, Expression);
        var handler = builder.BuildListHandler<TResult>();

        await MartenProvider.EnsureStorageExistsAsync(builder, token).ConfigureAwait(false);

        return await MartenProvider.ExecuteHandlerAsync(handler, token).ConfigureAwait(false);
    }

    public IAsyncEnumerable<T> ToAsyncEnumerable(CancellationToken token = default)
    {
        return MartenProvider.ExecuteAsyncEnumerable<T>(Expression, MartenProvider, token);
    }

    public Task<bool> AnyAsync(CancellationToken token)
    {
        return MartenProvider.ExecuteAsync<bool>(Expression, token, SingleValueMode.Any);
    }

    public Task<int> CountAsync(CancellationToken token)
    {
        return MartenProvider.ExecuteAsync<int>(Expression, token, SingleValueMode.Count);
    }

    public Task<long> CountLongAsync(CancellationToken token)
    {
        return MartenProvider.ExecuteAsync<long>(Expression, token, SingleValueMode.LongCount);
    }

    public Task<TResult> FirstAsync<TResult>(CancellationToken token) where TResult : notnull
    {
        return MartenProvider.ExecuteAsync<TResult>(Expression, token, SingleValueMode.First);
    }

    public Task<TResult?> FirstOrDefaultAsync<TResult>(CancellationToken token) where TResult : notnull
    {
        return MartenProvider.ExecuteAsync<TResult>(Expression, token, SingleValueMode.FirstOrDefault)!;
    }

    public Task<TResult> SingleAsync<TResult>(CancellationToken token) where TResult : notnull
    {
        return MartenProvider.ExecuteAsync<TResult>(Expression, token, SingleValueMode.Single);
    }

    public Task<TResult?> SingleOrDefaultAsync<TResult>(CancellationToken token) where TResult : notnull
    {
        return MartenProvider.ExecuteAsync<TResult>(Expression, token, SingleValueMode.SingleOrDefault)!;
    }

    public Task<TResult> SumAsync<TResult>(CancellationToken token) where TResult : notnull
    {
        return MartenProvider.ExecuteAsync<TResult>(Expression, token, SingleValueMode.Sum);
    }

    public Task<TResult> MinAsync<TResult>(CancellationToken token) where TResult : notnull
    {
        return MartenProvider.ExecuteAsync<TResult>(Expression, token, SingleValueMode.Min);
    }

    public Task<TResult> MaxAsync<TResult>(CancellationToken token) where TResult : notnull
    {
        return MartenProvider.ExecuteAsync<TResult>(Expression, token, SingleValueMode.Max);
    }

    public Task<double> AverageAsync(CancellationToken token)
    {
        return MartenProvider.ExecuteAsync<double>(Expression, token, SingleValueMode.Average);
    }

    public async Task<QueryPlan> ExplainAsync(FetchType fetchType = FetchType.FetchMany,
        CancellationToken token = default, Action<IConfigureExplainExpressions>? configureExplain = null)
    {
        var command = ToPreviewCommand(fetchType);
        CommandRunnerExtensions.PrefixWithExplain(command, configureExplain);

        // #6283: through the session's own connection, like the query itself, so the EXPLAIN sees what the session
        // sees: its open transaction and uncommitted writes, and any SET LOCAL or other setting on its connection
        await using var reader = await Session.ExecuteReaderAsync(command, token).ConfigureAwait(false);
        return (await CommandRunnerExtensions.ReadQueryPlanAsync(reader, command, token).ConfigureAwait(false))!;
    }

    public IMartenQueryable<T> Stats(out QueryStatistics stats)
    {
        Statistics = new QueryStatistics();
        stats = Statistics;

        return this;
    }

    internal IQueryHandler<TResult> BuildHandler<TResult>(SingleValueMode? mode = null) where TResult : notnull
    {
        var parser = new LinqQueryParser(MartenProvider, Session, Expression, mode);
        return parser.BuildHandler<TResult>();
    }

    public Task<int> StreamJsonArray(Stream destination, CancellationToken token)
    {
        return MartenProvider.StreamMany(Expression, destination, token);
    }

    public Task<int> StreamPagedJsonArray(Stream destination, int pageNumber, int pageSize, CancellationToken token)
    {
        if (pageNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(pageNumber), $"pageNumber = {pageNumber}. PageNumber cannot be below 1.");
        }

        if (pageSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), $"pageSize = {pageSize}. PageSize cannot be below 1.");
        }

        Statistics = new QueryStatistics();
        var statistics = Statistics;

        var paged = ((IQueryable<T>)this).Skip((pageNumber - 1) * pageSize).Take(pageSize).As<MartenLinqQueryable<T>>();

        return paged.MartenProvider.StreamPagedMany(paged.Expression, destination, pageNumber, pageSize, statistics, token);
    }

    public NpgsqlCommand ToPreviewCommand(FetchType fetchType)
    {
        // #5916: parse with the single value mode execution uses, so the preview is that SQL
        var parser = new LinqQueryParser(MartenProvider, Session, Expression, LinqQueryParser.ValueModeFor(fetchType));

        var command = new NpgsqlCommand();

        var sql = new CommandBuilder(command) {TenantId = Session.TenantId};

        parser.BuildDiagnosticCommand(sql);
        command.CommandText = sql.ToString();

        foreach (var documentType in parser.DocumentTypes()) Session.Database.EnsureStorageExists(documentType);

        return command;
    }

    public async Task<string> ToJsonArray(CancellationToken token)
    {
        var stream = Internal.SharedMemoryStreamManager.GetStream();
        await StreamJsonArray(stream, token).ConfigureAwait(false);
        stream.Position = 0;
        return await stream.ReadAllTextAsync().ConfigureAwait(false);
    }

    public Task StreamJsonFirst(Stream destination, CancellationToken token)
    {
        return MartenProvider.StreamJson<T>(destination, Expression, token, SingleValueMode.First);
    }

    public Task<int> StreamJsonFirstOrDefault(Stream destination, CancellationToken token)
    {
        return MartenProvider.StreamJson<T>(destination, Expression, token, SingleValueMode.FirstOrDefault);
    }

    /// <summary>
    /// Streams the first matching document as JSON to <paramref name="destination"/> and reads its
    /// <c>mt_version</c> in the SAME database round trip (see
    /// <see cref="MartenLinqQueryProvider.StreamOneWithVersion{T}"/>). Used by the ASP.NET Core
    /// <c>StreamOne</c> ETag support to avoid a follow-up metadata query.
    /// <para>
    /// <paramref name="shouldWriteBody"/> sees the version before the payload is copied, so a
    /// caller that answers <c>304 Not Modified</c> can decline the body it would only discard.
    /// </para>
    /// </summary>
    internal Task<StreamOneJsonResult> StreamJsonFirstOrDefaultWithVersion(Stream destination,
        Func<Guid?, long?, bool>? shouldWriteBody, CancellationToken token)
    {
        return MartenProvider.StreamOneWithVersion<T>(Expression, destination, shouldWriteBody, token);
    }

    public Task StreamJsonSingle(Stream destination, CancellationToken token)
    {
        return MartenProvider.StreamJson<T>(destination, Expression, token, SingleValueMode.Single);
    }

    public Task<int> StreamJsonSingleOrDefault(Stream destination, CancellationToken token)
    {
        return MartenProvider.StreamJson<T>(destination, Expression, token, SingleValueMode.SingleOrDefault);
    }

    public async Task<string> ToJsonFirst(CancellationToken token)
    {
        var stream = Internal.SharedMemoryStreamManager.GetStream();
        await StreamJsonFirst(stream, token).ConfigureAwait(false);
        stream.Position = 0;
        return await stream.ReadAllTextAsync().ConfigureAwait(false);
    }

    public async Task<string?> ToJsonFirstOrDefault(CancellationToken token)
    {
        var stream = Internal.SharedMemoryStreamManager.GetStream();
        var actual = await StreamJsonFirstOrDefault(stream, token).ConfigureAwait(false);
        if (actual == 0)
        {
            return null;
        }

        stream.Position = 0;
        return await stream.ReadAllTextAsync().ConfigureAwait(false);
    }

    public async Task<string> ToJsonSingle(CancellationToken token)
    {
        var stream = Internal.SharedMemoryStreamManager.GetStream();
        await StreamJsonSingle(stream, token).ConfigureAwait(false);
        stream.Position = 0;
        return await stream.ReadAllTextAsync().ConfigureAwait(false);
    }

    public async Task<string?> ToJsonSingleOrDefault(CancellationToken token)
    {
        var stream = Internal.SharedMemoryStreamManager.GetStream();
        var count = await StreamJsonSingleOrDefault(stream, token).ConfigureAwait(false);
        if (count == 0)
        {
            return null;
        }

        stream.Position = 0;
        return await stream.ReadAllTextAsync().ConfigureAwait(false);
    }
}
