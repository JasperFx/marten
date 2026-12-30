#nullable enable

using System;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Marten.Linq;
using Marten.Linq.QueryHandlers;
using Marten.Linq.Selectors;
using Marten.Services;
using Marten.Util;
using Npgsql;

namespace Marten.Internal.Sessions;

public partial class QuerySession
{
    private IConnectionLifetime _ownLifetime = null!;
    private QuerySession? _lifetimeOwner;

    /// <summary>
    ///     The connection lifetime this session runs on. #6469: a nested <c>ForTenant()</c> session reads and replaces
    ///     its root session's lifetime rather than keeping a copy of it. <c>BeginTransactionAsync()</c> and
    ///     <c>GetConnectionAsync()</c> replace a session's lifetime with a new one, so a nested session that kept its
    ///     own started a transaction (and took row locks) on a connection its root never wrote on, and the root's
    ///     <c>SaveChangesAsync()</c> waited on those locks until the command timed out.
    /// </summary>
    internal IConnectionLifetime ConnectionLifetime
    {
        get => _lifetimeOwner != null ? _lifetimeOwner.ConnectionLifetime : _ownLifetime;
        set
        {
            if (_lifetimeOwner != null)
            {
                _lifetimeOwner.ConnectionLifetime = value;
            }
            else
            {
                _ownLifetime = value;
            }
        }
    }

    /// <summary>
    ///     #6469: from now on this (nested) session uses the connection lifetime of <paramref name="root" />
    /// </summary>
    internal void UseConnectionLifetimeOf(QuerySession root)
    {
        _lifetimeOwner = root;
    }

    /// <summary>
    ///     Whether this session is inside a transaction that outlives the current call -- one the caller
    ///     opened with <see cref="SessionOptions.ForTransaction" />, an ambient <c>TransactionScope</c>, or an
    ///     explicit <c>BeginTransaction</c>. A flush on such a session is not a commit: the owner of the
    ///     transaction can still roll it back.
    /// </summary>
    internal bool HasSurvivingTransaction => ConnectionLifetime.HasSurvivingTransaction();

    internal record CommandExecution(NpgsqlCommand Command, IConnectionLifetime Lifetime);

    public Task<int> ExecuteAsync(NpgsqlCommand command, CancellationToken token = new())
    {
        RequestCount++;
        _store.CopyTables?.AssertOnlyOwnTables(command.CommandText);
        return _resilience.ExecuteAsync(static (e, t) => new ValueTask<int>(e.Lifetime.ExecuteAsync(e.Command, t)), new CommandExecution(command, ConnectionLifetime), token).AsTask();
    }

    public Task<DbDataReader> ExecuteReaderAsync(NpgsqlCommand command, CancellationToken token = default)
    {
        RequestCount++;
        _store.CopyTables?.AssertOnlyOwnTables(command.CommandText);
        return _resilience.ExecuteAsync(static (e, t) => new ValueTask<DbDataReader>(e.Lifetime.ExecuteReaderAsync(e.Command, t)), new CommandExecution(command, ConnectionLifetime), token).AsTask();
    }

    // #4810: IStorageSession db-neutral execution seam. The closed-shape read path builds an
    // NpgsqlCommand (BuildLoadCommand / BuildLoadManyCommand) and hands it to the storage session
    // as a DbCommand; Marten's session is Npgsql-backed, so it downcasts to the concrete path.
    public Task<DbDataReader> ExecuteReaderAsync(DbCommand command, CancellationToken token = default)
        => ExecuteReaderAsync((NpgsqlCommand)command, token);

    internal record BatchExecution(NpgsqlBatch Batch, IConnectionLifetime Lifetime);

    public Task<DbDataReader> ExecuteReaderAsync(NpgsqlBatch batch, CancellationToken token = default)
    {
        RequestCount++;
        if (_store.CopyTables is { } copy)
        {
            foreach (var command in batch.BatchCommands) copy.AssertOnlyOwnTables(command.CommandText);
        }

        // This is executing via Polly
        return _resilience.ExecuteAsync(static (e, t)
            => new ValueTask<DbDataReader>(e.Lifetime.ExecuteReaderAsync(e.Batch, t)),
            new BatchExecution(batch, ConnectionLifetime), token).AsTask();
    }

    internal async Task<T?> LoadOneAsync<T>(DbCommand command, ISelector<T> selector, CancellationToken token)
    {
        await using var reader = await ExecuteReaderAsync(command, token).ConfigureAwait(false);
        try
        {
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                return default;
            }

            return await selector.ResolveAsync(reader, token).ConfigureAwait(false);
        }
        finally
        {
            await reader.CloseAsync().ConfigureAwait(false);
        }
    }

    internal async Task<bool> StreamOne(DbCommand command, Stream stream, CancellationToken token)
    {
        await using var reader = await ExecuteReaderAsync(command, token).ConfigureAwait(false);
        try
        {
            return await reader.StreamOne(stream, token).ConfigureAwait(false) == 1;
        }
        finally
        {
            await reader.CloseAsync().ConfigureAwait(false);
        }
    }

    internal async Task<StreamOneReadResult> StreamOneWithVersion(DbCommand command, Stream stream,
        bool numericRevision, Func<Guid?, long?, bool>? shouldWriteBody, CancellationToken token)
    {
        await using var reader = await ExecuteReaderAsync(command, token).ConfigureAwait(false);

        try
        {
            return await reader.StreamOneWithVersion(stream, numericRevision, shouldWriteBody, token)
                .ConfigureAwait(false);
        }
        finally
        {
            await reader.CloseAsync().ConfigureAwait(false);
        }
    }

    internal async Task<int> StreamMany(DbCommand command, Stream stream, CancellationToken token)
    {
        await using var reader = await ExecuteReaderAsync(command, token).ConfigureAwait(false);

        try
        {
            return await reader.StreamMany(stream, token).ConfigureAwait(false);
        }
        finally
        {
            await reader.CloseAsync().ConfigureAwait(false);
        }
    }

    internal async Task<int> StreamPagedMany(DbCommand command, Stream stream, int pageNumber, int pageSize,
        QueryStatistics statistics, CancellationToken token)
    {
        await using var reader = await ExecuteReaderAsync(command, token).ConfigureAwait(false);

        try
        {
            return await reader.StreamPagedMany(stream, pageNumber, pageSize, statistics, token).ConfigureAwait(false);
        }
        finally
        {
            await reader.CloseAsync().ConfigureAwait(false);
        }
    }

    public async Task<T> ExecuteHandlerAsync<T>(IQueryHandler<T> handler, CancellationToken token)
    {
        var cmd = this.BuildCommand(handler);

        await using var reader = await ExecuteReaderAsync(cmd, token).ConfigureAwait(false);
        try
        {
            return await handler.HandleAsync(reader, this, token).ConfigureAwait(false);
        }
        finally
        {
            await reader.CloseAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask BeginTransactionAsync(CancellationToken token = default)
    {
        if (ConnectionLifetime is IAlwaysConnectedLifetime lifetime)
        {
            await lifetime.BeginTransactionAsync(token).ConfigureAwait(false);
        }
        else if (ConnectionLifetime is ITransactionStarter starter)
        {
            // #5881: the session owns the new lifetime from the moment it has it, before anything else is
            // awaited. StartAsync gives the connection back itself if it fails.
            var tx = await starter.StartAsync(token).ConfigureAwait(false);
            ConnectionLifetime = tx;
            await tx.BeginTransactionAsync(token).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException(
                $"The current lifetime {ConnectionLifetime} is neither a {nameof(IAlwaysConnectedLifetime)} nor a {nameof(ITransactionStarter)}");
        }
    }
}
