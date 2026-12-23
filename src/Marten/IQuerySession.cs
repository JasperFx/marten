#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using JasperFx.Events.Documents;
using Marten.Events;
using Marten.Internal.Sessions;
using Marten.Linq;
using Marten.Schema;
using Marten.Services.BatchQuerying;
using Marten.Storage;
using Marten.Storage.Metadata;
using Npgsql;
using Weasel.Core;
using Weasel.Postgresql.Tables.Indexes;

namespace Marten;

public interface IQuerySession: IDisposable, IAsyncDisposable, IDocumentReadOperations
{
    // #5216: IQuerySession already carries LoadAsync(Guid)/LoadAsync(string) with matching
    // signatures, so the read half of the store-agnostic contract binds implicitly. Query<T>()
    // is the one member that cannot: Marten returns IMartenQueryable<T> where the contract asks
    // for IQueryable<T>, and C# has no return-type covariance for interface implementation. A
    // default interface implementation forwards it here rather than making every concrete
    // session class carry the same one-liner.
    IQueryable<T> IDocumentReadOperations.Query<T>() => Query<T>();

    /// <summary>
    ///     The underlying Marten database for this session
    /// </summary>
    IMartenDatabase Database { get; }

    /// <summary>
    ///     The Npgsql connection this session uses, opening it first if need be. Use with caution.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Replaces the synchronous <c>Connection</c> property, removed in Marten 10 (#5861) because reading it
    ///         could open a connection without awaiting.
    ///     </para>
    ///     <para>
    ///         The connection belongs to the session: do not dispose it. On a session that would otherwise open
    ///         and close a connection per command, calling this pins the session to one connection and starts its
    ///         transaction, exactly as reading the old property did, so that work you run on the connection shares
    ///         the session's transaction. Not supported inside projections and subscriptions.
    ///     </para>
    /// </remarks>
    ValueTask<NpgsqlConnection> GetConnectionAsync(CancellationToken token = default);

    /// <summary>
    ///     The session specific logger for this session. Can be set for better integration
    ///     with custom diagnostics
    /// </summary>
    IMartenSessionLogger Logger { get; set; }

    /// <summary>
    ///     Request count
    /// </summary>
    int RequestCount { get; }

    /// <summary>
    ///     The document store that created this session
    /// </summary>
    IDocumentStore DocumentStore { get; }

    /// <summary>
    ///     The names of the tables this session reads, for SQL you write yourself. For the document of a projection that
    ///     keeps its prior version with <c>KeepPriorVersion()</c>, that is the table of the version this session uses
    ///     (see <see cref="SessionOptions.ProjectionVersions" />). For everything else it is the same answer as
    ///     <see cref="IReadOnlyStoreOptions.Schema" /> gives for the whole store.
    /// </summary>
    IDocumentSchemaResolver Schema => DocumentStore.Options.Schema;

    /// <summary>
    ///     Access to the event store functionality
    /// </summary>
    IQueryEventStore Events { get; }

    /// <summary>
    ///     Directly load the persisted JSON data for documents by Id
    /// </summary>
    IJsonLoader Json { get; }

    /// <summary>
    ///     Optional metadata describing the causation id for this
    ///     unit of work
    /// </summary>
    string? CausationId { get; set; }

    /// <summary>
    ///     Optional metadata describing the correlation id for this
    ///     unit of work
    /// </summary>
    string? CorrelationId { get; set; }

    /// <summary>
    /// The tenant id for this session. If not opened with a tenant id, this value will be "*DEFAULT*"
    /// </summary>
    string TenantId { get; }

    /// <summary>
    ///     Check if a document of type T with the given string id exists in the database
    ///     without loading or deserializing the document
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<bool> CheckExistsAsync<T>(string id, CancellationToken token = default) where T : notnull;

    /// <summary>
    ///     Check if a document of type T with the given int id exists in the database
    ///     without loading or deserializing the document
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<bool> CheckExistsAsync<T>(int id, CancellationToken token = default) where T : notnull;

    /// <summary>
    ///     Check if a document of type T with the given long id exists in the database
    ///     without loading or deserializing the document
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<bool> CheckExistsAsync<T>(long id, CancellationToken token = default) where T : notnull;

    /// <summary>
    ///     Check if a document of type T with the given Guid id exists in the database
    ///     without loading or deserializing the document
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<bool> CheckExistsAsync<T>(Guid id, CancellationToken token = default) where T : notnull;

    /// <summary>
    ///     Check if a document of type T with the given id exists in the database
    ///     without loading or deserializing the document
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<bool> CheckExistsAsync<T>(object id, CancellationToken token = default) where T : notnull;

    /// <summary>
    ///     Asynchronously find or load a single document of type T by a string id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<T?> LoadAsync<T>(string id, CancellationToken token = default) where T : notnull;

    /// <summary>
    /// Asynchronously find or load a single document of type T by a user supplied id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<T?> LoadAsync<T>(object id, CancellationToken token = default) where T : notnull;

    /// <summary>
    ///     Asynchronously load or find a single document of type T with either a numeric or Guid id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<T?> LoadAsync<T>(int id, CancellationToken token = default) where T : notnull;

    /// <summary>
    ///     Asynchronously load or find a single document of type T with either a numeric or Guid id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<T?> LoadAsync<T>(long id, CancellationToken token = default) where T : notnull;

    /// <summary>
    ///     Asynchronously load or find a single document of type T with either a numeric or Guid id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="id"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<T?> LoadAsync<T>(Guid id, CancellationToken token = default) where T : notnull;

    #region sample_querying_with_linq

    /// <summary>
    ///     Use Linq operators to query the documents
    ///     stored in Postgresql
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    new IMartenQueryable<T> Query<T>() where T : notnull;

    #endregion

    /// <summary>
    /// If you are querying for data against a projected event aggregation that is updated asynchronously
    /// through the async daemon, this method will ensure that you are querying against the latest events appended
    /// to the system by waiting for the aggregate to catch up to the current "high water mark" of the event store
    /// at the time this query is executed.
    /// </summary>
    /// <param name="timeout"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    IMartenQueryable<T> QueryForNonStaleData<T>(TimeSpan timeout) where T : notnull;

    /// <summary>
    /// A variation of <see cref="QueryForNonStaleData{T}(TimeSpan)"/> that lets you control what happens
    /// when the asynchronous projection cannot catch up to the current event store high-water mark within
    /// the timeout. With <see cref="NonStaleDataTimeoutMode.ReturnStaleData"/> the query returns the latest
    /// available data instead of throwing a <see cref="TimeoutException"/> — useful when an unreachable
    /// high-water mark (e.g. a gap left in mt_events_sequence by a failed append) would otherwise make
    /// every call throw.
    /// </summary>
    /// <param name="timeout"></param>
    /// <param name="timeoutMode">What to do if the projection has not caught up within <paramref name="timeout"/></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    IMartenQueryable<T> QueryForNonStaleData<T>(TimeSpan timeout, NonStaleDataTimeoutMode timeoutMode) where T : notnull;

    /// <summary>
    ///     Stream the results of a user-supplied query directly to a stream as a JSON array
    /// </summary>
    /// <param name="destination"></param>
    /// <param name="token"></param>
    /// <param name="sql"></param>
    /// <param name="parameters"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<int> StreamJson<T>(Stream destination, CancellationToken token, string sql, params object[] parameters);

    /// <summary>
    ///     Stream the results of a user-supplied query directly to a stream as a JSON array.
    ///     Use <paramref name="placeholder"/> to specify a character that will be replaced by positional parameters.
    /// </summary>
    /// <param name="destination"></param>
    /// <param name="token"></param>
    /// <param name="placeholder"></param>
    /// <param name="sql"></param>
    /// <param name="parameters"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<int> StreamJson<T>(Stream destination, CancellationToken token, char placeholder, string sql, params object[] parameters);

    /// <summary>
    ///     Stream the results of a user-supplied query directly to a stream as a JSON array
    /// </summary>
    /// <param name="destination"></param>
    /// <param name="sql"></param>
    /// <param name="parameters"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<int> StreamJson<T>(Stream destination, string sql, params object[] parameters);

    /// <summary>
    ///     Stream the results of a user-supplied query directly to a stream as a JSON array.
    ///     Use <paramref name="placeholder"/> to specify a character that will be replaced by positional parameters.
    /// </summary>
    /// <param name="destination"></param>
    /// <param name="placeholder"></param>
    /// <param name="sql"></param>
    /// <param name="parameters"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<int> StreamJson<T>(Stream destination, char placeholder, string sql, params object[] parameters);

    /// <summary>
    ///     Asynchronously queries the document storage table for the document type T by supplied SQL. See
    ///     https://martendb.io/documents/querying/sql.html for more information on usage.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="sql"></param>
    /// <param name="token"></param>
    /// <param name="parameters"></param>
    /// <returns></returns>
    Task<IReadOnlyList<T>> QueryAsync<T>(string sql, CancellationToken token, params object[] parameters);

    /// <summary>
    ///     Asynchronously queries the document storage table for the document type T by supplied SQL. See
    ///     https://martendb.io/documents/querying/sql.html for more information on usage.
    ///     Use <paramref name="placeholder"/> to specify a character that will be replaced by positional parameters.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="placeholder"></param>
    /// <param name="sql"></param>
    /// <param name="token"></param>
    /// <param name="parameters"></param>
    /// <returns></returns>
    Task<IReadOnlyList<T>> QueryAsync<T>(char placeholder, string sql, CancellationToken token, params object[] parameters);

    /// <summary>
    ///     Asynchronously queries the document storage table for the document type T by supplied SQL. See
    ///     https://martendb.io/documents/querying/sql.html for more information on usage.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="sql"></param>
    /// <param name="parameters"></param>
    /// <returns></returns>
    Task<IReadOnlyList<T>> QueryAsync<T>(string sql, params object[] parameters);

    /// <summary>
    ///     Asynchronously queries the document storage table for the document type T by supplied SQL. See
    ///     https://martendb.io/documents/querying/sql.html for more information on usage.
    ///     Use <paramref name="placeholder"/> to specify a character that will be replaced by positional parameters.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="placeholder"></param>
    /// <param name="sql"></param>
    /// <param name="parameters"></param>
    /// <returns></returns>
    Task<IReadOnlyList<T>> QueryAsync<T>(char placeholder, string sql, params object[] parameters);

    /// <summary>
    ///     Define a batch of deferred queries and load operations to be conducted in one asynchronous request to the
    ///     database for potentially performance
    /// </summary>
    /// <returns></returns>
    IBatchedQuery CreateBatchQuery();

    /// <summary>
    ///     An async query that is compiled so a copy of the DbCommand can be used directly in subsequent requests.
    /// </summary>
    /// <typeparam name="TDoc">The document</typeparam>
    /// <typeparam name="TOut">The output</typeparam>
    /// <param name="query">The instance of a compiled query</param>
    /// <param name="token">A cancellation token</param>
    /// <returns>A task for a single item query result</returns>
    Task<TOut> QueryAsync<TDoc, TOut>(ICompiledQuery<TDoc, TOut> query, CancellationToken token = default) where TDoc : notnull;

    /// <summary>
    ///     Stream a single JSON document to the destination using a compiled query
    /// </summary>
    /// <param name="query"></param>
    /// <param name="destination"></param>
    /// <param name="token"></param>
    /// <typeparam name="TDoc"></typeparam>
    /// <typeparam name="TOut"></typeparam>
    /// <returns></returns>
    Task<bool> StreamJsonOne<TDoc, TOut>(ICompiledQuery<TDoc, TOut> query, Stream destination,
        CancellationToken token = default) where TDoc : notnull;

    /// <summary>
    ///     Stream many documents as a JSON array to the destination using a compiled query
    /// </summary>
    /// <param name="query"></param>
    /// <param name="destination"></param>
    /// <param name="token"></param>
    /// <typeparam name="TDoc"></typeparam>
    /// <typeparam name="TOut"></typeparam>
    /// <returns></returns>
    Task<int> StreamJsonMany<TDoc, TOut>(ICompiledQuery<TDoc, TOut> query, Stream destination,
        CancellationToken token = default) where TDoc : notnull;

    /// <summary>
    ///     Fetch the JSON representation of a single document using a compiled query
    /// </summary>
    /// <param name="query"></param>
    /// <param name="token"></param>
    /// <typeparam name="TDoc"></typeparam>
    /// <typeparam name="TOut"></typeparam>
    /// <returns></returns>
    Task<string?> ToJsonOne<TDoc, TOut>(ICompiledQuery<TDoc, TOut> query, CancellationToken token = default) where TDoc : notnull;

    /// <summary>
    ///     Fetch the JSON array representation of a list of documents using a compiled query
    /// </summary>
    /// <param name="query"></param>
    /// <param name="token"></param>
    /// <typeparam name="TDoc"></typeparam>
    /// <typeparam name="TOut"></typeparam>
    /// <returns></returns>
    Task<string> ToJsonMany<TDoc, TOut>(ICompiledQuery<TDoc, TOut> query, CancellationToken token = default) where TDoc : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(params string[] ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(IEnumerable<string> ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(params Guid[] ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(IEnumerable<Guid> ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(params int[] ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(IEnumerable<int> ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(params long[] ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(IEnumerable<long> ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, params string[] ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, IEnumerable<string> ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, params Guid[] ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, IEnumerable<Guid> ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, params int[] ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, IEnumerable<int> ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, params long[] ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by id
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, IEnumerable<long> ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by their <see cref="DateOnly" /> id (#6341)
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(params DateOnly[] ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by their <see cref="DateOnly" /> id (#6341)
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(IEnumerable<DateOnly> ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by their <see cref="DateOnly" /> id (#6341)
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, params DateOnly[] ids) where T : notnull;

    /// <summary>
    ///     Load or find multiple documents by their <see cref="DateOnly" /> id (#6341)
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, IEnumerable<DateOnly> ids) where T : notnull;

    /// <summary>
    ///     Retrieve the current known version of the given document
    ///     according to this session. Will return null if the document is
    ///     not part of this session
    /// </summary>
    /// <param name="entity"></param>
    /// <returns></returns>
    Guid? VersionFor<TDoc>(TDoc entity) where TDoc : notnull;

    /// <summary>
    ///     Performs an asynchronous full text search against <typeparamref name="TDoc" />
    /// </summary>
    /// <param name="queryText">The text to search for.  May contain lexeme patterns used by PostgreSQL for full text searching</param>
    /// <param name="regConfig">
    ///     The dictionary config passed to the 'to_tsquery' function, must match the config parameter used
    ///     by <seealso cref="DocumentMapping.AddFullTextIndex(string)" />
    /// </param>
    /// <remarks>
    ///     See: https://www.postgresql.org/docs/10/static/textsearch-controls.html#TEXTSEARCH-PARSING-QUERIES
    /// </remarks>
    Task<IReadOnlyList<TDoc>> SearchAsync<TDoc>(string queryText,
        string regConfig = FullTextIndexDefinition.DefaultRegConfig,
        CancellationToken token = default);

    /// <summary>
    ///     Performs an asynchronous full text search against <typeparamref name="TDoc" /> using the 'plainto_tsquery' function
    /// </summary>
    /// <param name="queryText">The text to search for.  May contain lexeme patterns used by PostgreSQL for full text searching</param>
    /// <param name="regConfig">
    ///     The dictionary config passed to the 'to_tsquery' function, must match the config parameter used
    ///     by <seealso cref="DocumentMapping.AddFullTextIndex(string)" />
    /// </param>
    /// <remarks>
    ///     See: https://www.postgresql.org/docs/10/static/textsearch-controls.html#TEXTSEARCH-PARSING-QUERIES
    /// </remarks>
    Task<IReadOnlyList<TDoc>> PlainTextSearchAsync<TDoc>(string searchTerm,
        string regConfig = FullTextIndexDefinition.DefaultRegConfig, CancellationToken token = default);

    /// <summary>
    ///     Performs an asynchronous full text search against <typeparamref name="TDoc" /> using the 'phraseto_tsquery' search
    ///     function
    /// </summary>
    /// <param name="queryText">The text to search for.  May contain lexeme patterns used by PostgreSQL for full text searching</param>
    /// <param name="regConfig">
    ///     The dictionary config passed to the 'to_tsquery' function, must match the config parameter used
    ///     by <seealso cref="DocumentMapping.AddFullTextIndex(string)" />
    /// </param>
    /// <remarks>
    ///     See: https://www.postgresql.org/docs/10/static/textsearch-controls.html#TEXTSEARCH-PARSING-QUERIES
    /// </remarks>
    Task<IReadOnlyList<TDoc>> PhraseSearchAsync<TDoc>(string searchTerm,
        string regConfig = FullTextIndexDefinition.DefaultRegConfig, CancellationToken token = default);

    /// <summary>
    ///     Performs an asynchronous full text search against <typeparamref name="TDoc" /> using the 'websearch_to_tsquery'
    ///     search function
    /// </summary>
    /// <param name="searchTerm">
    ///     The text to search for.  Uses an alternative syntax to the other search functions, similar to
    ///     the one used by web search engines
    /// </param>
    /// <param name="regConfig">
    ///     The dictionary config passed to the 'websearch_to_tsquery' function, must match the config
    ///     parameter used by <seealso cref="DocumentMapping.AddFullTextIndex(string)" />
    /// </param>
    /// <param name="token"></param>
    /// <remarks>
    ///     Supported from Postgres 11
    ///     See: https://www.postgresql.org/docs/11/static/textsearch-controls.html#TEXTSEARCH-PARSING-QUERIES
    /// </remarks>
    Task<IReadOnlyList<TDoc>> WebStyleSearchAsync<TDoc>(string searchTerm,
        string regConfig = FullTextIndexDefinition.DefaultRegConfig, CancellationToken token = default);

    /// <summary>
    ///     Performs an asynchronous full text search against <typeparamref name="TDoc" /> using prefix matching.
    ///     Each word in the search term is treated as a prefix, so "Priced" will match "PricedIdeaScreening".
    ///     This is useful for searching enum values stored as strings or other concatenated identifiers.
    /// </summary>
    /// <param name="searchTerm">The text to search for. Each word is treated as a prefix.</param>
    /// <param name="regConfig">
    ///     The dictionary config passed to the 'to_tsquery' function, must match the config parameter used
    ///     by <seealso cref="DocumentMapping.AddFullTextIndex(string)" />
    /// </param>
    /// <param name="token"></param>
    /// <remarks>
    ///     Uses PostgreSQL's to_tsquery with the :* prefix matching operator.
    ///     Raw input is safe: each word is quoted as a tsquery lexeme, so a term carrying
    ///     '&amp;', '|', '!', '(', ')', ':', '\'' or '\\' searches for those characters rather
    ///     than being parsed as query syntax (#5568).
    ///     See: https://www.postgresql.org/docs/current/textsearch-controls.html#TEXTSEARCH-PARSING-QUERIES
    /// </remarks>
    Task<IReadOnlyList<TDoc>> PrefixSearchAsync<TDoc>(string searchTerm,
        string regConfig = FullTextIndexDefinition.DefaultRegConfig, CancellationToken token = default);

    /// <summary>
    ///     Fetch the entity version and last modified time from the database
    /// </summary>
    /// <param name="entity"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<DocumentMetadata> MetadataForAsync<T>(T entity,
        CancellationToken token = default) where T : notnull;

    /// <summary>
    ///     Access data from another tenant and apply document or event updates to this
    ///     IDocumentSession for a separate tenant
    /// </summary>
    /// <param name="tenantId"></param>
    /// <returns></returns>
    ITenantQueryOperations ForTenant(string tenantId);

    /// <summary>
    ///     Execute a single command against the database with this session's connection
    /// </summary>
    /// <param name="command"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<int> ExecuteAsync(NpgsqlCommand command, CancellationToken token = new());

    /// <summary>
    ///     Execute a single command against the database with this session's connection and return the results
    /// </summary>
    /// <param name="command"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<DbDataReader> ExecuteReaderAsync(NpgsqlCommand command, CancellationToken token = default);

    /// <summary>
    ///     Advanced sql query methods, to allow you to query the database
    ///     beyond what you can do with LINQ.
    /// </summary>
    IAdvancedSql AdvancedSql { get; }

    /// <summary>
    /// Use a query plan to execute a query
    /// </summary>
    /// <param name="plan"></param>
    /// <param name="token"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    Task<T> QueryByPlanAsync<T>(IQueryPlan<T> plan, CancellationToken token = default);

    /// <summary>
    ///     Fetch the next value of a PostgreSQL sequence by name (optionally schema-qualified).
    ///     The underlying call is the Postgres <c>nextval()</c> function. The returned value is
    ///     cast to <see cref="int" /> in SQL; use
    ///     <see cref="NextSequenceValueAsLong(string, CancellationToken)" /> when the sequence
    ///     may exceed <see cref="int.MaxValue" />.
    /// </summary>
    Task<int> NextSequenceValue(string sequenceName, CancellationToken token = default);

    /// <summary>
    ///     Fetch the next value of a PostgreSQL sequence described by a <see cref="DbObjectName" />.
    ///     The underlying call is the Postgres <c>nextval()</c> function. The returned value is
    ///     cast to <see cref="int" /> in SQL; use
    ///     <see cref="NextSequenceValueAsLong(DbObjectName, CancellationToken)" /> when the sequence
    ///     may exceed <see cref="int.MaxValue" />.
    /// </summary>
    Task<int> NextSequenceValue(DbObjectName sequenceName, CancellationToken token = default);

    /// <summary>
    ///     Fetch the next value of a PostgreSQL sequence by name (optionally schema-qualified)
    ///     as a 64-bit integer, matching the native type of <c>nextval()</c>.
    /// </summary>
    Task<long> NextSequenceValueAsLong(string sequenceName, CancellationToken token = default);

    /// <summary>
    ///     Fetch the next value of a PostgreSQL sequence described by a <see cref="DbObjectName" />
    ///     as a 64-bit integer, matching the native type of <c>nextval()</c>.
    /// </summary>
    Task<long> NextSequenceValueAsLong(DbObjectName sequenceName, CancellationToken token = default);


}
