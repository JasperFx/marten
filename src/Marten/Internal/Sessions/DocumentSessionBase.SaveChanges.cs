#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core.Exceptions;
using JasperFx.Events;
using JasperFx.Core.Reflection;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Dcb;
using Marten.Exceptions;
using Npgsql;
using Weasel.Core;

namespace Marten.Internal.Sessions;

public abstract partial class DocumentSessionBase
{
    public async Task SaveChangesAsync(CancellationToken token = default)
    {
        assertNotDisposed();

        processChangeTrackers();
        if (!_workTracker.HasOutstandingWork())
        {
            // #5276: a session whose only work was reading a DCB boundary lands here. Nothing is
            // written, so nothing enforces the boundary -- and the read does not carry over to the
            // next unit of work either.
            ForgetPendingDcbBoundaryAssertions();

            // jasperfx#1050: nothing to commit, so nothing to roll back either. What a fetch registered is
            // what the database holds, so it is written back as long as this session owns its transaction.
            publishAggregateWrites(_workTracker);
            return;
        }

        // A refused commit draws no event sequences, so it must not reach the tombstone write in the catch below
        try
        {
            _workTracker.AssertVersionsPinnedForCommitAreUnchanged();
        }
        catch (Exception)
        {
            discardAggregateWrites();
            throw;
        }

        // #6455: opted in, the before-save listeners run before the session's events are prepared (Fisher's order), so
        // events a listener appends, streams it starts and session metadata it sets are part of this save
        var listenersFirst = Options.EventGraph.RunBeforeSaveListenersBeforeEventProcessing;
        if (listenersFirst)
        {
            foreach (var listener in Listeners)
            {
                await listener.BeforeSaveChangesAsync(this, token).ConfigureAwait(false);
            }
        }

        // #6491: what the save queues from here on is derived from the pending streams, and a failed save takes it
        // back out, so that a second SaveChangesAsync on this session sends each of those operations once
        _workTracker.StartTrackingSaveOperations();
        try
        {
            await Options.EventGraph.ProcessEventsAsync(this, token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _workTracker.DiscardSaveOperations();

            // An inline projection may already have applied this unit of work to a registered instance
            discardAggregateWrites();
            await tryApplyTombstoneEventsAsync(token).ConfigureAwait(false);

            throw;
        }
        finally
        {
            _workTracker.StopTrackingSaveOperations();
        }

        try
        {
            _workTracker.Sort(Options);

            if (Options.AutoCreateSchemaObjects != AutoCreate.None)
            {
                foreach (var operationType in operationDocumentTypes())
                {
                    await Database.EnsureStorageExistsAsync(operationType, token).ConfigureAwait(false);
                }
            }

            if (!listenersFirst)
            {
                await runBeforeSaveListenersAfterEventProcessingAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            _workTracker.DiscardSaveOperations();
            throw;
        }

        // #5343 wired up IMessageBatch.BeforeCommitAsync, which Marten promised (IMessageBatch :
        // IMessageSink, IChangeListener) but never called. #5353 moved WHERE it is called from. It
        // used to run here, before the UpdateBatch was built and before the transaction was even
        // open, so it fired for units of work that went on to fail -- and there is no rollback hook
        // on IChangeListener to take it back. The batch is now enlisted as an ITransactionParticipant
        // in StartMessageBatch below, which runs it after every operation has succeeded and
        // immediately before the COMMIT. See MessageBatchTransactionParticipant.
        var batch = new UpdateBatch(_workTracker.AllOperations);

        try
        {
            await ExecuteBatchAsync(batch, token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // #6491
            _workTracker.DiscardSaveOperations();

            // jasperfx#1050: nothing reaches the aggregate write cache from a failed commit, and nothing
            // it owed is carried over to the next one
            discardAggregateWrites();
            throw;
        }

        // #6004: before the listeners, so an AfterCommitAsync listener can carry the position on
        recordAppendedPosition();

        // #6472: committed, so what the inline projections stored in the identity maps is what the database holds
        forgetAggregatesProjectedInThisSave();

        publishAggregateWrites(_workTracker);

        if (_messageBatch != null)
        {
            await _messageBatch.AfterCommitAsync(this, _workTracker, token).ConfigureAwait(false);
            // This is important, we need to throw this away on every commit and start w/ a fresh
            // one on new transactions
            _messageBatch = null;
            discardMessageBatchParticipant();
        }


        resetDirtyChecking();

        EjectPatchedTypes(_workTracker);
        Logger.RecordSavedChanges(this, _workTracker);

        foreach (var listener in Listeners)
        {
            await listener.AfterCommitAsync(this, _workTracker, token).ConfigureAwait(false);
        }

        // Need to clear the unit of work here
        _workTracker.Reset();

        // #5276: and with it any boundary this save read but never appended to.
        ForgetPendingDcbBoundaryAssertions();
    }

    /// <summary>
    ///     #6455: by default the before-save listeners run after the session's events were prepared and their operations
    ///     queued. An event a listener appended then was written with no timestamp or metadata, and a stream it started
    ///     was lost, so the save is refused instead.
    /// </summary>
    private async Task runBeforeSaveListenersAfterEventProcessingAsync(CancellationToken token)
    {
        foreach (var listener in Listeners)
        {
            var before = PendingEventCount.Of(_workTracker.Streams);

            await listener.BeforeSaveChangesAsync(this, token).ConfigureAwait(false);

            if (PendingEventCount.Of(_workTracker.Streams) == before) continue;

            // As for any failure after the events were processed: nothing reaches the aggregate write cache, and the
            // sequences a Rich append reserved are burned with tombstones
            discardAggregateWrites();
            await tryApplyTombstoneEventsAsync(token).ConfigureAwait(false);

            throw new InvalidOperationException(
                $"The session listener {listener.GetType().FullNameInCode()} appended events or started an event stream in {nameof(IDocumentSessionListener.BeforeSaveChangesAsync)}(). Marten has already prepared the session's events at that point, so those events would be stored without their timestamp and metadata, or lost (marten#6455). Append the events before calling SaveChangesAsync(), or set opts.Events.{nameof(IEventStoreOptions.RunBeforeSaveListenersBeforeEventProcessing)} = true to run the before-save listeners before Marten prepares the session's events.");
        }
    }

    /// <summary>
    ///     #6004: where the events this session committed are, for
    ///     <see cref="IDocumentStore.WaitForProjectionsAsync(EventStorePosition, IReadOnlyList{Type}, TimeSpan, CancellationToken)" />.
    ///     The highest event sequence any <c>SaveChangesAsync</c> on this session appended, with the session's database
    ///     and tenant. Null until a commit appends events.
    /// </summary>
    /// <remarks>
    ///     Under <c>UseTenantPartitionedEvents</c> every tenant draws its own sequence, so the position is the one of
    ///     the session's own tenant, or of the one tenant the commit appended for when that is another. A commit that
    ///     appends for several tenants other than the session's records the first of them.
    /// </remarks>
    public EventStorePosition? LastAppendedPosition { get; private set; }

    private void recordAppendedPosition()
    {
        var streams = _workTracker.Streams;
        if (streams.Count == 0) return;

        string? tenantId = TenantId;
        long highest = 0;

        if (Options.Events.UseTenantPartitionedEvents)
        {
            var appended = streams.Where(x => x.Events.Count > 0).ToList();
            if (appended.Count == 0) return;

            if (appended.All(x => x.TenantId != TenantId)) tenantId = appended[0].TenantId;

            foreach (var stream in appended.Where(x => x.TenantId == tenantId))
            {
                highest = Math.Max(highest, stream.Events.Max(x => x.Sequence));
            }
        }
        else
        {
            foreach (var stream in streams)
            {
                foreach (var @event in stream.Events)
                {
                    highest = Math.Max(highest, @event.Sequence);
                }
            }
        }

        if (highest <= 0) return;

        // Only ever forward: a later commit on the same session cannot move the position back
        if (LastAppendedPosition != null && LastAppendedPosition.TenantId == tenantId &&
            LastAppendedPosition.Sequence >= highest)
        {
            return;
        }

        LastAppendedPosition = new EventStorePosition(Database.Identifier, tenantId, highest);
    }

    private IMessageBatch? _messageBatch;
    private MessageBatchTransactionParticipant? _messageBatchParticipant;

    internal virtual async ValueTask<IMessageBatch> StartMessageBatch()
    {
        if (_messageBatch == null)
        {
            _messageBatch = await Options.Events.MessageOutbox.CreateBatch(this).ConfigureAwait(false);

            // #5353: the batch's before-commit hook is a transaction participant, not something
            // SaveChangesAsync calls on its way in. That is what keeps it off the failure path.
            _messageBatchParticipant =
                new MessageBatchTransactionParticipant(_messageBatch, this, () => _workTracker);
            AddTransactionParticipant(_messageBatchParticipant);
        }

        return _messageBatch;
    }

    private void discardMessageBatchParticipant()
    {
        if (_messageBatchParticipant == null) return;

        RemoveTransactionParticipant(_messageBatchParticipant);
        _messageBatchParticipant = null;
    }

    bool IStorageOperations.EnableSideEffectsOnInlineProjections => Options.Events.EnableSideEffectsOnInlineProjections;

    async ValueTask<IMessageSink> IStorageOperations.GetOrStartMessageSink()
    {
        return await StartMessageBatch().ConfigureAwait(false);
    }

    private IEnumerable<Type> operationDocumentTypes()
    {
        // Single-pass HashSet so we don't enumerate Operations() twice (once for
        // Select, once for the Distinct hash) and don't allocate intermediate
        // LINQ enumerator chains on every SaveChanges. #6273: StorageFeatures is left out when it has no
        // extended schema objects, because there is no storage behind it to check.
        var types = new HashSet<Type>();
        foreach (var op in _workTracker.Operations())
        {
            var documentType = op.DocumentType;
            if (documentType != null && Options.Storage.HasRuntimeStorageFor(documentType))
            {
                types.Add(documentType);
            }
        }

        return types;
    }

    private static DcbTagVersionAssertion? findLostDcbBoundary(IReadOnlyList<OperationPage> pages)
    {
        foreach (var page in pages)
        {
            foreach (var operation in page.Operations)
            {
                if (operation is DcbTagVersionAssertion { Conflict: not null } assertion) return assertion;
            }
        }

        return null;
    }

    internal record PagesExecution(IReadOnlyList<OperationPage> Pages, IConnectionLifetime Connection,
        IReadOnlyList<ITransactionParticipant>? Participants)
    {
        /// <summary>
        ///     The per-operation failures from the <i>most recent</i> attempt. Replaced by
        ///     <see cref="BeginAttempt" /> rather than appended to across retries.
        /// </summary>
        public List<Exception> Exceptions { get; private set; } = new();

        /// <summary>
        ///     #5585. Hands the next attempt a clean list.
        /// </summary>
        /// <remarks>
        ///     This record is the state object the write pipeline carries across retries, so a list built once
        ///     in an initializer was shared by every attempt. <c>ExecuteBatchPagesAsync</c> branches on the
        ///     <i>count</i> -- one exception is rethrown as itself, more than one becomes an
        ///     <see cref="AggregateException" /> -- so a single operation failing the same way twice turned
        ///     attempt 1's honest rethrow into attempt 2's AggregateException. The caller's exception type
        ///     depended on how many times the batch happened to be retried, and
        ///     <c>WriteRetryClassifier.Flatten</c> then classified attempt 2 from a graph that still held
        ///     attempt 1's failure.
        /// </remarks>
        public List<Exception> BeginAttempt()
        {
            Exceptions = new List<Exception>();
            return Exceptions;
        }
    }

    /// <summary>
    ///     #5528. True when this session's isolation level makes replaying a computed unit of work unsound.
    /// </summary>
    /// <remarks>
    ///     <c>ReadCommitted</c> (the default) and <c>ReadUncommitted</c> take a fresh snapshot per statement, so a
    ///     replay re-reads whatever it needs and the precomputed SQL means the same thing it did the first time.
    ///     From <c>RepeatableRead</c> upwards the transaction is pinned to one snapshot -- Marten even begins it
    ///     eagerly at session construction for <c>Serializable</c> -- so a replay in a fresh transaction commits
    ///     work derived from a snapshot that no longer exists. <c>Unspecified</c>/<c>Chaos</c> are not in the list
    ///     because they are not levels Marten sets a transaction to.
    /// </remarks>
    internal bool retriesAreUnsoundForThisSession() =>
        SessionOptions.IsolationLevel is IsolationLevel.RepeatableRead
            or IsolationLevel.Serializable
            or IsolationLevel.Snapshot;

    internal async Task ExecuteBatchAsync(IUpdateBatch batch, CancellationToken token)
    {
        // TODO -- double check this isn't getting done multiple times
        if (Options.AutoCreateSchemaObjects != AutoCreate.None)
        {
            foreach (var documentType in batch.DocumentTypes())
            {
                // #6273: queued SQL with no extended schema objects has nothing to create
                if (!Options.Storage.HasRuntimeStorageFor(documentType)) continue;

                await Database.EnsureStorageExistsAsync(documentType, token).ConfigureAwait(false);
            }
        }

        // A participant's BeforeCommitAsync runs between the writes and the COMMIT, so a save that has one needs the
        // COMMIT on its own
        var pages = batch is UpdateBatch updates
            ? updates.BuildPages(this,
                _transactionParticipants.Count == 0 && Options.Advanced.CommitInWriteBatch &&
                ConnectionLifetime.CanCommitWithBatch())
            : batch.BuildPages(this);
        if (CopyTables is { } copy)
        {
            foreach (var page in pages) page.CopyTables = copy;
        }

        if (!pages.Any())
        {
            // #4685: a rebuild-mode ProjectionUpdateBatch that routed every document insert
            // into its bulk-copy buffer has no command pages but still carries pending COPY
            // work in its transaction participant. Batch-level participants are only ever
            // populated on the daemon path, so this doesn't change inline-session behavior
            // (UpdateBatch.TransactionParticipants is always empty).
            if (batch.TransactionParticipants is not { Count: > 0 })
            {
                return;
            }
        }

        // Merge participants from both the batch (async daemon) and the session (inline projections)
        IReadOnlyList<ITransactionParticipant>? participants = null;
        if (batch.TransactionParticipants is { Count: > 0 } && _transactionParticipants.Count > 0)
        {
            var merged = new List<ITransactionParticipant>(batch.TransactionParticipants);
            merged.AddRange(_transactionParticipants);
            participants = merged;
        }
        else if (batch.TransactionParticipants is { Count: > 0 })
        {
            participants = batch.TransactionParticipants;
        }
        else if (_transactionParticipants.Count > 0)
        {
            participants = _transactionParticipants;
        }
        var execution = new PagesExecution(pages, ConnectionLifetime, participants);

        try
        {
            try
            {

                await executeBeforeCommitListeners(batch).ConfigureAwait(false);

                // #5262: the WRITE pipeline, not the general one. A unit of work carries event appends
                // and is not idempotent, so it may only be replayed when the previous attempt is known
                // to have left nothing behind. See WriteRetryClassifier.
                //
                // #5528: and at RepeatableRead or above, NO replay is sound, so the pipeline is skipped
                // entirely rather than consulted. Marten replays the operations it already computed, not
                // the application code that computed them, and at these isolation levels the session's
                // transaction took its snapshot at the first read -- so any successful replay commits
                // decisions derived from a snapshot the server has since rejected or discarded. That is
                // exactly the lost update #5528 fixed for 40001, and 40P01 (deadlock) had the same flaw
                // for the same structural reason. Deliberately broader than refusing those two SQLSTATEs:
                // 53xxx/55xxx/57P03/58xxx abort a transaction that already held a snapshot too, so
                // singling out class 40 would leave the same hole open one error code over. Marten never
                // asks for these levels itself, so the async daemon and every default ReadCommitted
                // session keep the full retry behaviour.
                //
                // #6360: and whatever the isolation level, no replay can succeed in a transaction the caller owns
                // (SessionOptions.ForTransaction, an ambient TransactionScope). A replay needs a fresh transaction,
                // PostgreSQL has aborted the caller's one, and Marten cannot begin another in its place -- the
                // replays only ran into 25P02 and buried the real failure under SessionTransactionUnusableException.
                // Attempt once and hand the caller the original failure, so their own retry can replay THEIR unit
                // of work, which is the only thing that can succeed.
                if (retriesAreUnsoundForThisSession() || !ConnectionLifetime.CanReplayInAFreshTransaction())
                {
                    await execution.Connection
                        .ExecuteBatchPagesAsync(execution.Pages, execution.Exceptions, token, execution.Participants)
                        .ConfigureAwait(false);
                }
                else
                {
                    await Options.WriteResiliencePipeline.ExecuteAsync(
                        static (e, t) => new ValueTask(e.Connection.ExecuteBatchPagesAsync(e.Pages, e.BeginAttempt(), t, e.Participants)), execution, token).ConfigureAwait(false);
                }

                await executeAfterCommitListeners(batch).ConfigureAwait(false);
            }
            catch (DcbConcurrencyException e) when (findLostDcbBoundary(pages) is { } assertion)
            {
                // jasperfx#1316: say where the boundary moved. Only a lost boundary pays for the read, and only
                // after the save's transaction is gone.
                var described = await assertion.DescribeConflictAsync(Database, token).ConfigureAwait(false);
                if (described != null) throw described;

                ExceptionDispatchInfo.Throw(e);
            }
            catch (Exception e)
            {
                // #5914: the failing statement's own operation, not the first one that recognises the error
                MartenExceptionTransformer.InOrder(Options.Advanced.ExceptionTransforms,
                    OperationPage.TransformsFor(pages, e)).TransformAndThrow(e);
            }

            if (execution.Exceptions.Count == 1)
            {
                var ex = execution.Exceptions.Single();
                ExceptionDispatchInfo.Throw(ex);
            }

            if (execution.Exceptions.Any())
            {
                throw new AggregateException(execution.Exceptions);
            }
        }
        catch (CommittedSaveException)
        {
            // The events are in the database, so their sequences must not be covered with tombstones
            throw;
        }
        catch (Exception)
        {
            await tryApplyTombstoneEventsAsync(token).ConfigureAwait(false);
            throw;
        }
        finally
        {
            // Operations can hold pooled buffers that back their command parameters, and the
            // resilience pipeline above may execute the same batch more than once - so the rentals
            // belong to the unit of work, not to a single execution. See #5262.
            foreach (var page in pages)
            {
                foreach (var operation in page.Operations)
                {
                    if (operation is IDisposable disposable) disposable.Dispose();
                }
            }
        }
    }

    private async Task executeAfterCommitListeners(IUpdateBatch batch)
    {
        try
        {
            await batch.PostUpdateAsync(this).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Logger.LogFailure(new NpgsqlCommand(), e);
        }
    }

    private async Task executeBeforeCommitListeners(IUpdateBatch batch)
    {
        try
        {
            await batch.PreUpdateAsync(this).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Logger.LogFailure(new NpgsqlCommand(), e);
        }
    }

    /// <remarks>
    ///     #5688: never awaited. See <see cref="Marten.Events.EventGraph.EnqueueTombstones" />.
    /// </remarks>
    protected virtual Task tryApplyTombstoneEventsAsync(CancellationToken token)
    {
        if (Options.EventGraph.TryCreateTombstoneBatch(this, out var tombstoneBatch))
        {
            Options.EventGraph.EnqueueTombstones(tombstoneBatch);
        }

        return Task.CompletedTask;
    }
}
