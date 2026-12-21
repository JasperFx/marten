using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Exceptions;
using Marten.Exceptions;
using Marten.Services;
using Npgsql;

namespace Marten.Internal.Sessions;

internal class ExternalTransaction: ConnectionLifetimeBase, IAlwaysConnectedLifetime
{
    private readonly SessionOptions _options;

    public ExternalTransaction(SessionOptions options)
    {
        if (options.Connection == null || options.Transaction == null)
        {
            throw new ArgumentOutOfRangeException(nameof(options),
                "Neither the connection nor the transaction can be null in this usage");
        }

        Connection = options.Connection!;
        Transaction = options.Transaction;
        _options = options;
        ExceptionTransforms = options.ExceptionTransforms;

        CommandTimeout = _options.Timeout ?? Connection?.CommandTimeout ?? 30;
    }

    public int CommandTimeout { get; set; }

    public NpgsqlTransaction Transaction { get; }

    /// <summary>
    ///     #5583: the caller supplied this transaction and owns its lifecycle, so from Marten's point of
    ///     view it is always surviving -- a failure inside it outlives the call that caused it, and Marten
    ///     must not roll it back on the caller's behalf. All this changes is that the NEXT use of the
    ///     session names the original failure instead of handing back a bare 25P02.
    /// </summary>
    protected internal override bool HasSurvivingTransaction => true;

    /// <summary>
    ///     #6360: <see cref="BeginTransactionAsync" /> cannot replace the caller's transaction, even when Marten
    ///     commits it (<c>shouldAutoCommit</c>), so a replay of a failed commit has nowhere to run.
    /// </summary>
    protected internal override bool CanReplayInAFreshTransaction => false;

    public virtual ValueTask DisposeAsync()
    {
        return new ValueTask();
    }

    public virtual void Dispose()
    {
        // Nothing
    }

    public virtual Task ApplyAsync(NpgsqlCommand command, CancellationToken token)
    {
        command.Connection = Connection;
        command.Transaction = Transaction;
        command.CommandTimeout = CommandTimeout;

        return Task.CompletedTask;
    }

    public virtual Task ApplyAsync(NpgsqlBatch batch, CancellationToken token)
    {
        batch.Connection = Connection;
        batch.Transaction = Transaction;
        batch.Timeout = CommandTimeout;

        return Task.CompletedTask;
    }

    public async Task CommitAsync(CancellationToken token)
    {
        if (_options.OwnsTransactionLifecycle)
        {
            await Transaction.CommitAsync(token).ConfigureAwait(false);
            await Transaction.DisposeAsync().ConfigureAwait(false);
        }
    }

    public Task RollbackAsync(CancellationToken token)
    {
        if (_options.OwnsTransactionLifecycle)
        {
            // #5688: never with the caller's token -- see TransactionalConnection.RollbackAsync.
            return Transaction.RollbackAsync(CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public NpgsqlConnection Connection { get; }

    public ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken token)
    {
        return new ValueTask<NpgsqlConnection>(Connection);
    }

    public ValueTask BeginTransactionAsync(CancellationToken token)
    {
        return new ValueTask();
    }

    public async Task<int> ExecuteAsync(NpgsqlCommand command,
        CancellationToken token = new())
    {
        await ApplyAsync(command, token).ConfigureAwait(false);

        Logger.OnBeforeExecute(command);

        try
        {
            var returnValue = await command.ExecuteNonQueryAsync(token)
                .ConfigureAwait(false);
            Logger.LogSuccess(command);

            return returnValue;
        }
        catch (Exception e)
        {
            noteTransactionFailure(e);
            handleCommandException(command, e);
            throw;
        }
    }

    public async Task<DbDataReader> ExecuteReaderAsync(NpgsqlCommand command, CancellationToken token = default)
    {
        await ApplyAsync(command, token).ConfigureAwait(false);

        Logger.OnBeforeExecute(command);

        try
        {
            var reader = await command.ExecuteReaderAsync(token)
                .ConfigureAwait(false);

            Logger.LogSuccess(command);

            return reader;
        }
        catch (Exception e)
        {
            noteTransactionFailure(e);
            handleCommandException(command, e);
            throw;
        }
    }

    public async Task<DbDataReader> ExecuteReaderAsync(NpgsqlBatch batch, CancellationToken token = default)
    {
        await ApplyAsync(batch, token).ConfigureAwait(false);

        Logger.OnBeforeExecute(batch);

        try
        {
            var reader = await batch.ExecuteReaderAsync(token)
                .ConfigureAwait(false);

            Logger.LogSuccess(batch);

            return reader;
        }
        catch (Exception e)
        {
            noteTransactionFailure(e);
            handleCommandException(batch, e);
            throw;
        }
    }




    public async Task ExecuteBatchPagesAsync(IReadOnlyList<OperationPage> pages,
        List<Exception> exceptions, CancellationToken token,
        IReadOnlyList<ITransactionParticipant>? participants = null)
    {
        try
        {
            await BeginTransactionAsync(token).ConfigureAwait(false);
            foreach (var page in pages)
            {
                var batch = page.Compile();
                await ApplyAsync(batch, token).ConfigureAwait(false);
                await using var reader = await executePageReaderAsync(page, batch, token).ConfigureAwait(false);
                await page.ApplyCallbacksAsync(reader, exceptions, token).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            // #6074: a failed rollback -- a broken connection took the transaction with it -- must not replace
            // the failure that caused it
            if (_options.OwnsTransactionLifecycle)
            {
                await Transaction.RollbackAfterFailureAsync(Logger).ConfigureAwait(false);
            }

            Logger.LogFailure(new NpgsqlCommand(), e);
            transformAndThrow(pages, e);
        }

        if (exceptions.Count == 1)
        {
            var ex = exceptions.Single();
            ExceptionDispatchInfo.Throw(ex);
        }

        if (exceptions.Any())
        {
            throw new AggregateException(exceptions);
        }

        if (participants is { Count: > 0 })
        {
            foreach (var participant in participants)
            {
                await participant.BeforeCommitAsync(Connection, Transaction, token).ConfigureAwait(false);
            }
        }

        await CommitAsync(token).ConfigureAwait(true);

        // #5603: only now is the participants' work durable. A participant holding provisional state
        // -- the EF Core change tracker -- accepts it here, never in BeforeCommitAsync, because that
        // method runs inside the retried block and may have run more than once.
        if (participants is { Count: > 0 })
        {
            foreach (var participant in participants)
            {
                await participant.AfterCommitAsync(token).ConfigureAwait(false);
            }
        }
    }

}


