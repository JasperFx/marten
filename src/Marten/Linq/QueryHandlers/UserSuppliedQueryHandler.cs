#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using Marten.Internal;
using Marten.Internal.Storage;
using Marten.Linq.Selectors;
using Marten.Linq.SqlGeneration;
using Marten.Services;
using Npgsql;
using Weasel.Postgresql;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Linq.QueryHandlers;

internal class UserSuppliedQueryHandler<T>: IQueryHandler<IReadOnlyList<T>>
{
    private readonly char _placeholder;
    private readonly object[] _parameters;
    private readonly ISelectClause _selectClause;
    private readonly ISelector<T> _selector;
    private readonly string _sql;

    public UserSuppliedQueryHandler(IStorageSession session, char placeholder, string sql, object[] parameters)
    {
        _sql = sql.TrimStart();
        _placeholder = placeholder;
        _parameters = parameters;
        SqlContainsCustomSelect = _sql.StartsWith("select", StringComparison.OrdinalIgnoreCase)
                                  || IsWithFollowedBySelect(_sql);

        _selectClause = GetSelectClause(session);
        _selector = (ISelector<T>)_selectClause.BuildSelector(session);
    }

    public bool SqlContainsCustomSelect { get; }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        if (!SqlContainsCustomSelect)
        {
            _selectClause.Apply(builder);

            // #6442: always a space between the document's select and the caller's text. " where " goes in
            // front only of a fragment that neither starts with a clause keyword nor carries a where of its own
            // (such as ", other_table o where ...").
            if (StartsWithClauseKeyword(_sql) || _sql.Contains(" where ", StringComparison.OrdinalIgnoreCase))
            {
                builder.Append(" ");
            }
            else
            {
                builder.Append(" where ");
            }
        }


        var firstParameter = _parameters.FirstOrDefault();

        if (_parameters.Length == 1 && firstParameter != null && firstParameter.IsAnonymousType())
        {
            NamedParameterHelper.AppendSqlWithNamedParameters(builder, _sql, firstParameter);
        }
        else
        {
            var cmdParameters = builder.AppendWithParameters(_sql, _placeholder);
            if (cmdParameters.Length != _parameters.Length)
            {
                throw new InvalidOperationException("Wrong number of supplied parameters");
            }

            for (var i = 0; i < cmdParameters.Length; i++)
            {
                if (_parameters[i] == null!)
                {
                    cmdParameters[i].Value = DBNull.Value;
                }
                else
                {
                    cmdParameters[i].Value = _parameters[i];
                    cmdParameters[i].NpgsqlDbType =
                        PostgresqlProvider.Instance.ToParameterType(_parameters[i].GetType());
                }
            }
        }
    }

    public async Task<IReadOnlyList<T>> HandleAsync(DbDataReader reader, IStorageSession session,
        CancellationToken token)
    {
        var list = new List<T>();

        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var item = await _selector.ResolveAsync(reader, token).ConfigureAwait(false);
            list.Add(item);
        }

        return list;
    }

    public Task<int> StreamJson(Stream stream, DbDataReader reader, CancellationToken token)
    {
        return reader.As<NpgsqlDataReader>().StreamMany(stream, token);
    }


    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    private ISelectClause GetSelectClause(IStorageSession session)
    {
        if (typeof(T) == typeof(string))
        {
            return new ScalarStringSelectClause(string.Empty, string.Empty);
        }

        // #6336: this store's view of the mapping, so a value type only another store registered reads as JSON
        var isMapped = session is IMartenSession martenSession
            ? martenSession.Options.HasTypeMapping(typeof(T))
            : PostgresqlProvider.Instance.HasTypeMapping(typeof(T));

        if (isMapped)
        {
            // Value types can be null via Nullable<T> (ScalarSelectClause<T>); reference types like
            // byte[] are already naturally nullable and can't close over Nullable<T>, so they need
            // the ScalarClassSelectClause<T> counterpart instead.
            return typeof(T).IsValueType
                ? typeof(ScalarSelectClause<>).CloseAndBuildAs<ISelectClause>(string.Empty, string.Empty, typeof(T))
                : typeof(ScalarClassSelectClause<>).CloseAndBuildAs<ISelectClause>(string.Empty, string.Empty, typeof(T));
        }


        if (SqlContainsCustomSelect)
        {
            return new DataSelectClause<T>(string.Empty, string.Empty);
        }

        return (ILinqDocumentStorage)session.StorageFor(typeof(T));
    }

    // #6442: the words a fragment can start with that must follow the document's select without a "where"
    private static readonly string[] _clauseKeywords =
    [
        "where", "order", "limit", "offset", "group", "having", "window", "fetch", "for",
        "join", "inner", "left", "right", "full", "cross", "natural", "union", "intersect", "except"
    ];

    internal static bool StartsWithClauseKeyword(string sql)
    {
        return _clauseKeywords.Any(keyword => StartsWithWord(sql, keyword));
    }

    private static bool StartsWithWord(string sql, string word)
    {
        if (!sql.StartsWith(word, StringComparison.OrdinalIgnoreCase)) return false;
        if (sql.Length == word.Length) return true;

        var next = sql[word.Length];
        return char.IsWhiteSpace(next) || next == '(';
    }

    private static bool IsWithFollowedBySelect(string sql)
    {
        // #6442: a common table expression starts the text. A "with" anywhere else, such as inside a string
        // literal of a where fragment, does not make the text a whole select.
        if (!StartsWithWord(sql, "with")) return false;

        var parenthesesLevel = 0;
        var isWithBlockDetected = false;

         for (var i = 0; i < sql.Length; i++)
         {
             var c = sql[i];

            // Check for parentheses to handle nested structures
            if (c == '(')
            {
                parenthesesLevel++;
            }
            else if (c == ')')
            {
                parenthesesLevel--;
            }

            // Detect the beginning of the WITH block
            if (!isWithBlockDetected && i < sql.Length - 4 && sql.Substring(i, 4).Equals("with", StringComparison.OrdinalIgnoreCase))
            {
                isWithBlockDetected = true;
            }

            // Detect the beginning of the SELECT block only if WITH block is detected and at top-level
            if (isWithBlockDetected && i < sql.Length - 6 && sql.Substring(i, 6).Equals("select", StringComparison.OrdinalIgnoreCase) && parenthesesLevel == 0)
            {
                return true;
            }
        }

        return false;
    }
}
