#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Marten.Events.Projections;
using Marten.Services;
using Npgsql;

namespace Marten.Internal.Sessions;

/// <summary>
///     marten#6420: for a session that asked for the new version of a projection. A session opens without waiting for the
///     database, so whether that version is complete is decided here, before the first command runs.
/// </summary>
internal sealed class ProjectionVersionCheckingLifetime: IConnectionLifetime, ITransactionStarter
{
    private readonly ProjectionVersionSets _versions;
    private readonly ProjectionVersionSet _set;
    private bool _isReady;

    public ProjectionVersionCheckingLifetime(IConnectionLifetime inner, ProjectionVersionSets versions,
        ProjectionVersionSet set)
    {
        Inner = inner;
        _versions = versions;
        _set = set;
    }

    public IConnectionLifetime Inner { get; }

    public IMartenSessionLogger Logger
    {
        get => Inner.Logger;
        set => Inner.Logger = value;
    }

    public int CommandTimeout => Inner.CommandTimeout;

    public async Task<int> ExecuteAsync(NpgsqlCommand command, CancellationToken token = new())
    {
        await assertReadyAsync(token).ConfigureAwait(false);
        return await Inner.ExecuteAsync(command, token).ConfigureAwait(false);
    }

    public async Task<DbDataReader> ExecuteReaderAsync(NpgsqlCommand command, CancellationToken token = default)
    {
        await assertReadyAsync(token).ConfigureAwait(false);
        return await Inner.ExecuteReaderAsync(command, token).ConfigureAwait(false);
    }

    public async Task<DbDataReader> ExecuteReaderAsync(NpgsqlBatch batch, CancellationToken token = default)
    {
        await assertReadyAsync(token).ConfigureAwait(false);
        return await Inner.ExecuteReaderAsync(batch, token).ConfigureAwait(false);
    }

    public async Task ExecuteBatchPagesAsync(IReadOnlyList<OperationPage> pages, List<Exception> exceptions,
        CancellationToken token, IReadOnlyList<ITransactionParticipant>? participants = null)
    {
        await assertReadyAsync(token).ConfigureAwait(false);
        await Inner.ExecuteBatchPagesAsync(pages, exceptions, token, participants).ConfigureAwait(false);
    }

    public async Task<IAlwaysConnectedLifetime> StartAsync(CancellationToken token)
    {
        await assertReadyAsync(token).ConfigureAwait(false);

        return Inner switch
        {
            IAlwaysConnectedLifetime connected => connected,
            ITransactionStarter starter => await starter.StartAsync(token).ConfigureAwait(false),
            _ => throw new InvalidOperationException(
                $"The inner connection lifetime {Inner} does not implement {nameof(ITransactionStarter)}")
        };
    }

    public ValueTask DisposeAsync() => Inner.DisposeAsync();

    public void Dispose() => Inner.Dispose();

    private async ValueTask assertReadyAsync(CancellationToken token)
    {
        if (_isReady) return;

        await _versions.AssertReadyAsync(_set, token).ConfigureAwait(false);
        _isReady = true;
    }
}
