using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Blocks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using Marten.Events.Aggregation;
using Marten.Events.Archiving;
using Marten.Events.Dcb;
using Marten.Events.Projections;
using Marten.Internal;
using Marten.Internal.Operations;
using Marten.Internal.Sessions;
using Marten.Patching;
using Marten.Services;
using Weasel.Core;

namespace Marten.Events.Daemon.Internals;

/// <summary>
///     Incrementally built batch command for projection updates
/// </summary>
public class ProjectionUpdateBatch: IUpdateBatch, IAsyncDisposable, IDisposable, ISessionWorkTracker
{
    private readonly List<Type> _documentTypes = new();
    private readonly List<OperationPage> _pages = new();
    private readonly List<ITransactionParticipant> _transactionParticipants = new();

    private readonly List<Weasel.Storage.IStorageOperation> _patches = new();
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly ProjectionOptions _settings;
    private readonly CancellationToken _token;

    private IMessageBatch? _batch;
    private OperationPage? _current;
    private DocumentSessionBase _session;
    private readonly RebuildBulkCopyBuffer? _bulkCopy;
    private bool _bulkCopyParticipantRegistered;
    private ExceptionDispatchInfo? _operationFailure;

    internal ProjectionUpdateBatch(ProjectionOptions settings,
        DocumentSessionBase? session, ShardExecutionMode mode, CancellationToken token)
    {
        _settings = settings;
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _token = token;
        Mode = mode;

        // #4685 PR 3: rebuild batches can opt into flushing document inserts through the
        // BulkWriter (binary COPY) path. Continuous batches never do — the per-row UPSERT
        // path is unchanged there by design.
        if (settings.RebuildWithBulkCopy && mode == ShardExecutionMode.Rebuild)
        {
            _bulkCopy = new RebuildBulkCopyBuffer(session.Database, session.Providers, ((IMartenSession)session).Serializer);
        }

        Queue = new Block<Weasel.Storage.IStorageOperation>(processOperationAsync);

        startNewPage(session);
    }

    private IMartenSession Session => _session ?? throw new InvalidOperationException("Session already released");

    public List<IChangeListener> Listeners { get; } = new();

    public ShardExecutionMode Mode { get; }

    public bool ShouldApplyListeners { get; set; }

    /// <summary>
    /// #4685 PR 1 plumbing: classifies the batch as <see cref="BatchFlushMode.InsertOnly"/> when
    /// every queued operation carries <see cref="OperationRole.Insert"/>, or
    /// <see cref="BatchFlushMode.Mixed"/> otherwise. Maintained incrementally as operations
    /// arrive; once demoted to <c>Mixed</c> it stays there for the lifetime of the batch (the
    /// transition is monotonic). Subsequent PRs in the #4685 series dispatch the BulkWriter
    /// (binary <c>COPY</c>) flush path on this signal; <b>this PR is plumbing only and does
    /// not change the flush behavior</b>.
    /// </summary>
    public BatchFlushMode FlushMode { get; private set; } = BatchFlushModeClassifier.Initial;

    /// <summary>
    ///     #4685 PR 3: true when this batch was built for a rebuild with
    ///     <see cref="ProjectionOptions.RebuildWithBulkCopy"/> enabled. Sessions whose work
    ///     tracker is this batch wrap document inserts in <see cref="BulkCopyableInsert"/> so
    ///     the batch can route them to the BulkWriter (binary COPY) flush. Fixed at
    ///     construction, so reads from the daemon's parallel worker threads are safe.
    /// </summary>
    internal bool AcceptsBulkInserts => _bulkCopy is not null;

    // TODO -- make this private
    public Block<Weasel.Storage.IStorageOperation> Queue { get; }

    /// <summary>
    ///     The key under which an operation that could not be configured is named on the faulting
    ///     exception's <see cref="Exception.Data" />. Deliberately <c>static readonly</c> rather than
    ///     <c>const</c>: a const is inlined into the caller's IL, so an assembly compiled against one
    ///     value would keep reading that key after Marten started writing another.
    /// </summary>
    public static readonly string FailedOperationDataKey = "Marten.FailedOperation";

    public async ValueTask DisposeAsync()
    {
        Queue.Complete();

        await Queue.DisposeAsync().ConfigureAwait(false);

        foreach (var page in _pages) page.ReleaseSession();

        // #5228: the daemon's own path to the same leak. A participant registered by an EF Core
        // projection holds an open placeholder connection that it only releases inside
        // BeforeCommitAsync; a batch that fails before or during the flush must not strand it.
        // Participant disposal is idempotent, so a clean commit makes this a no-op.
        foreach (var participant in _transactionParticipants)
        {
            switch (participant)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;

                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }

        _transactionParticipants.Clear();

        if (_session != null)
        {
            await _session.DisposeAsync().ConfigureAwait(true);
            _session = null;
        }

        Dispose(false);
        GC.SuppressFinalize(this);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }


    IEnumerable<IDeletion> IUnitOfWork.Deletions()
    {
        throw new NotSupportedException();
    }

    IEnumerable<IDeletion> IUnitOfWork.DeletionsFor<T>()
    {
        throw new NotSupportedException();
    }

    IEnumerable<IDeletion> IUnitOfWork.DeletionsFor(Type documentType)
    {
        throw new NotSupportedException();
    }

    IEnumerable<object> IUnitOfWork.Updates()
    {
        throw new NotSupportedException();
    }

    IEnumerable<object> IUnitOfWork.Inserts()
    {
        throw new NotSupportedException();
    }

    IEnumerable<T> IUnitOfWork.UpdatesFor<T>()
    {
        throw new NotSupportedException();
    }

    IEnumerable<T> IUnitOfWork.InsertsFor<T>()
    {
        throw new NotSupportedException();
    }

    IEnumerable<T> IUnitOfWork.AllChangedFor<T>()
    {
        throw new NotSupportedException();
    }

    IList<StreamAction> IUnitOfWork.Streams()
    {
        throw new NotSupportedException();
    }

    IEnumerable<Weasel.Storage.IStorageOperation> IUnitOfWork.Operations()
    {
        throw new NotSupportedException();
    }

    IEnumerable<Weasel.Storage.IStorageOperation> IUnitOfWork.OperationsFor<T>()
    {
        throw new NotSupportedException();
    }

    IEnumerable<Weasel.Storage.IStorageOperation> IUnitOfWork.OperationsFor(Type documentType)
    {
        throw new NotSupportedException();
    }

    IEnumerable<object> IChangeSet.Updated => throw new NotSupportedException();

    IEnumerable<object> IChangeSet.Inserted => throw new NotSupportedException();

    IEnumerable<IDeletion> IChangeSet.Deleted => throw new NotSupportedException();

    IEnumerable<IEvent> IChangeSet.GetEvents()
    {
        throw new NotSupportedException();
    }

    IEnumerable<StreamAction> IChangeSet.GetStreams()
    {
        throw new NotSupportedException();
    }

    IChangeSet IChangeSet.Clone()
    {
        throw new NotSupportedException();
    }

    void ISessionWorkTracker.Reset()
    {
        throw new NotSupportedException();
    }

    // Slices are built side by side
    private readonly ConcurrentDictionary<(string? TenantId, object StreamId), bool> _archives = new();

    /// <summary>
    /// marten#6554: did an earlier operation of this batch archive the stream? The tenant is null when events have none.
    /// </summary>
    internal bool Archives(string? tenantId, object streamId) => _archives.ContainsKey((tenantId, streamId));

    private ProjectionEventWriter? _eventWriter;

    /// <summary>
    /// Stores the events that the page appends, see <see cref="ProjectionEventWriter"/>
    /// </summary>
    internal ProjectionEventWriter EventWriter => _eventWriter ??= new ProjectionEventWriter(_session, this);

    private readonly ConcurrentDictionary<DcbTagVersionBump, bool> _dcbVersionBumps = new();

    /// <summary>
    /// marten#6555: an event that this page appends carries the tag, so a DCB boundary that read the tag before is out of date
    /// </summary>
    internal void CollectDcbVersionBump(DcbTagVersionBump bump) => _dcbVersionBumps.TryAdd(bump, true);

    // Behind all appends and in one order for the whole page, as an ordinary save does it, so that a page and a save
    // don't lock the rows of the same tags crosswise
    private void moveDcbTagVersions()
    {
        if (_dcbVersionBumps.IsEmpty) return;

        var events = ((IMartenSession)_session).Options.EventGraph;
        foreach (var bumps in DcbTagVersionBumpOperation.Sort(_dcbVersionBumps.Keys).Chunk(MaximumBumpsPerStatement))
        {
            applyOperation(new DcbTagVersionBumpOperation(events, bumps));
        }
    }

    // Each takes three parameters, and PostgreSQL allows 65,535 in a command
    private const int MaximumBumpsPerStatement = 5000;

    void ISessionWorkTracker.Add(Weasel.Storage.IStorageOperation operation)
    {
        if (operation is ArchiveStreamOperation { Archives: { } stream }) _archives[stream] = true;

        Queue.Post(operation);
    }

    void ISessionWorkTracker.Sort(StoreOptions options)
    {
        throw new NotSupportedException();
    }

    private readonly List<StreamAction> _streams = new();

    /// <summary>
    /// marten#6557: taken by EventGraph around finding or adding a stream of this batch, because slices append side by side
    /// </summary>
    internal object StreamLock { get; } = new();

    List<StreamAction> ISessionWorkTracker.Streams => _streams;


    IReadOnlyList<Weasel.Storage.IStorageOperation> ISessionWorkTracker.AllOperations => throw new NotSupportedException();

    void ISessionWorkTracker.Eject<T>(T document)
    {
        throw new NotSupportedException();
    }

    void ISessionWorkTracker.EjectAllOfType(Type type)
    {
        throw new NotSupportedException();
    }

    bool ISessionWorkTracker.TryFindStream(string streamKey, string? tenantId, out StreamAction stream)
    {
        stream = _streams
            .FirstOrDefault(x => x.Key == streamKey && (tenantId == null || x.TenantId == tenantId));

        return stream != null;
    }

    bool ISessionWorkTracker.TryFindStream(Guid streamId, string? tenantId, out StreamAction stream)
    {
        stream = _streams
            .FirstOrDefault(x => x.Id == streamId && (tenantId == null || x.TenantId == tenantId));

        return stream != null;
    }

    bool ISessionWorkTracker.HasOutstandingWork()
    {
        throw new NotSupportedException();
    }

    // A projection session never commits through SaveChangesAsync(), so there is nothing to check a pin against
    void ISessionWorkTracker.PinVersionForCommit(StreamAction stream, long version)
    {
    }

    void ISessionWorkTracker.AssertVersionsPinnedForCommitAreUnchanged()
    {
        throw new NotSupportedException();
    }

    public void EjectAll()
    {
        throw new NotSupportedException();
    }

    public void PurgeOperations<T, TId>(TId id) where T : notnull where TId : notnull
    {
        // Do nothing here
    }

    public IReadOnlyList<Type> DocumentTypes()
    {
        return _documentTypes;
    }

    public async Task PostUpdateAsync(IMartenSession session)
    {
        if (!ShouldApplyListeners)
        {
            return;
        }

        if (_settings.AsyncListeners.Count == 0 && Listeners.Count == 0 && _batch == null)
        {
            return;
        }

        var unitOfWorkData = new UnitOfWork(_pages.SelectMany(x => x.Operations));
        foreach (var listener in _settings.AsyncListeners)
        {
            await listener.AfterCommitAsync((IDocumentSession)session, unitOfWorkData, _token)
                .ConfigureAwait(false);
        }
        foreach (var listener in Listeners)
        {
            await listener.AfterCommitAsync((IDocumentSession)session, unitOfWorkData, _token)
                .ConfigureAwait(false);
        }

        // #5353: the message batch's before hook is a transaction participant rather than a
        // listener, so its after hook is fired here rather than falling out of the loop above.
        if (_batch != null)
        {
            await _batch.AfterCommitAsync((IDocumentSession)session, unitOfWorkData, _token)
                .ConfigureAwait(false);
        }
    }

    public async Task PreUpdateAsync(IMartenSession session)
    {
        if (!ShouldApplyListeners)
        {
            return;
        }

        if (_settings.AsyncListeners.Count == 0 && Listeners.Count == 0)
        {
            return;
        }

        var unitOfWorkData = new UnitOfWork(_pages.SelectMany(x => x.Operations));
        foreach (var listener in _settings.AsyncListeners)
        {
            await listener.BeforeCommitAsync((IDocumentSession)session, unitOfWorkData, _token)
                .ConfigureAwait(false);
        }
        foreach (var listener in Listeners)
        {
            await listener.BeforeCommitAsync((IDocumentSession)session, unitOfWorkData, _token)
                .ConfigureAwait(false);
        }
    }

    public IReadOnlyList<ITransactionParticipant> TransactionParticipants => _transactionParticipants;

    public void AddTransactionParticipant(ITransactionParticipant participant)
    {
        _transactionParticipants.Add(participant);
    }

    public IReadOnlyList<OperationPage> BuildPages(IMartenSession session)
    {
        if (_token.IsCancellationRequested)
        {
            return Array.Empty<OperationPage>();
        }

        // Guard against empty batches
        return _pages.Where(x => x.Operations.Any()).ToList();
    }

    public async Task WaitForCompletion()
    {
        await Queue.WaitForCompletionAsync().ConfigureAwait(false);

        _operationFailure?.Throw();

        foreach (var patch in _patches)
        {
            // #6361: a Patch<T>() the projection never gave an action writes nothing; leave it out of the page
            if (PatchOperation.WritesNothing(patch)) continue;

            applyOperation(patch);
        }

        if (_streams.Any())
        {
            var eventStorage = _session.EventStorage();
            foreach (var stream in _streams)
            {
                // #5062: an Append side effect that ended up with no events has nothing to
                // write, and calling mt_quick_append_events with empty arrays is a wasted
                // round trip at best. Before PrepareEvents, which needs an event (marten#6558).
                if (stream.ActionType != StreamActionType.Start && !stream.Events.Any())
                {
                    continue;
                }

                // A StartStream without events still needs its mt_streams row
                if (!stream.Events.Any())
                {
                    applyOperation(eventStorage.InsertStream(stream));
                    continue;
                }

                stream.PrepareEvents(0, ((IMartenSession)_session).Options.EventGraph, new Queue<long>(), _session);

                // marten#6557, marten#6558: the same way as the events that a projection raises
                if (stream.ActionType == StreamActionType.Start)
                {
                    EventWriter.StartStream(stream, applyOperation);
                }
                else
                {
                    EventWriter.QuickAppendEvents(stream, applyOperation);
                }
            }
        }

        moveDcbTagVersions();
    }

    private void startNewPage(IMartenSession session)
    {
        if (_token.IsCancellationRequested)
        {
            return;
        }

        _current = new OperationPage(session);
        _pages.Add(_current);
    }

    private Task processOperationAsync(Weasel.Storage.IStorageOperation operation, CancellationToken _)
    {
        if (_token.IsCancellationRequested || _operationFailure != null)
        {
            return Task.CompletedTask;
        }

        // If there's one patch, then everything needs to be queued up for later
        if (operation is PatchOperation || _patches.Any())
        {
            _patches.Add(operation);
            return Task.CompletedTask;
        }

        try
        {
            applyOperation(operation);
        }
        catch (Exception e)
        {
            // #5497: the page now holds a half-configured command. Keep the exception and fault the
            // batch in WaitForCompletion, before any page runs; the queue itself would only log it.
            describeFailedOperation(operation, e);
            _operationFailure = ExceptionDispatchInfo.Capture(e);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// #5497 follow up: say which operation could not be configured. The exception reaches the daemon
    /// from <see cref="WaitForCompletion" /> and is logged there against the shard and event range, but
    /// a failure raised inside a serializer names neither the document type nor the operation that was
    /// writing it -- the reader is left to infer both from a stack frame. The description goes onto
    /// <see cref="Exception.Data" />, the channel MartenExceptionTransformer already uses to carry the
    /// NpgsqlCommand, and onto the session log next to the failure.
    ///
    /// The exception is deliberately NOT wrapped. The daemon decides whether a shard failure is a real
    /// failure or a shutdown side effect by inspecting the exception, and the skip-poison-pill options
    /// key off exception type as well; a wrapper would change what both of those see for the sake of a
    /// better message.
    /// </summary>
    private void describeFailedOperation(Weasel.Storage.IStorageOperation operation, Exception e)
    {
        var description = describe(operation);

        try
        {
            e.Data[FailedOperationDataKey] = description;

            // A disposed batch has already released the session, and the captured exception is the
            // one that matters -- neither a null session nor a logger that throws may replace it.
            _session?.Logger.LogFailure(e,
                $"Unable to configure the {description} while building a projection update batch. The batch will not be executed.");
        }
        catch (Exception)
        {
        }
    }

    private static string describe(Weasel.Storage.IStorageOperation operation)
    {
        var operationType = operation.GetType().FullNameInCode();

        try
        {
            return $"{operation.Role()} operation {operationType} for document type {operation.DocumentType?.FullNameInCode() ?? "unknown"}";
        }
        catch (Exception)
        {
            // An operation too broken to configure may well be too broken to describe
            return operationType;
        }
    }

    private void applyOperation(Weasel.Storage.IStorageOperation operation)
    {
        // #4685 PR 3: BulkWriter (binary COPY) dispatch for rebuild batches. Wrapped document
        // inserts are buffered for a COPY flush inside the batch transaction; the arrival of
        // any non-insert document operation drains the buffer back onto the per-row command
        // pages in original order (graceful degradation — a mixed batch just doesn't get the
        // COPY win). Operations with OperationRole.Events (progression writes, event-table
        // maintenance) are neutral: they never touch document tables, and every daemon batch
        // carries a progression write, so treating them as demoting would make the COPY path
        // unreachable.
        if (_bulkCopy != null)
        {
            if (operation is BulkCopyableInsert insert)
            {
                if (!_bulkCopy.Demoted && _bulkCopy.TryBuffer(insert))
                {
                    _documentTypes.Fill(insert.DocumentType);
                    FlushMode = BatchFlushModeClassifier.WithOperation(FlushMode, OperationRole.Insert);

                    if (!_bulkCopyParticipantRegistered)
                    {
                        // Lazy registration keeps participant-only execution from kicking in
                        // for batches that never buffered anything.
                        AddTransactionParticipant(_bulkCopy);
                        _bulkCopyParticipantRegistered = true;
                    }

                    return;
                }

                // Demoted batch (or a document shape without a bulk loader): fall back to the
                // original per-row insert operation.
                operation = insert.Inner;
            }
            else if (!_bulkCopy.Demoted && demotesBulkCopy(operation.Role()))
            {
                foreach (var drained in _bulkCopy.Demote())
                {
                    appendToPage(drained.Inner);
                }
            }
        }

        appendToPage(operation);
    }

    private static bool demotesBulkCopy(OperationRole role)
    {
        // Insert keeps the insert-only premise; Events-role operations target the event /
        // progression tables and are independent of document-table write order. Anything
        // else (update, upsert, patch, delete, ad-hoc SQL) could depend on a buffered insert
        // being visible, so the buffer drains and the batch stays on the per-row path.
        return role != OperationRole.Insert && role != OperationRole.Events;
    }

    private void appendToPage(Weasel.Storage.IStorageOperation operation)
    {
        _current.Append(operation);

        _documentTypes.Fill(operation.DocumentType);

        // #4685 PR 1 plumbing: keep FlushMode in sync with the operations queued so far.
        FlushMode = BatchFlushModeClassifier.WithOperation(FlushMode, operation.Role());

        if (_session != null && !_token.IsCancellationRequested && _current.Count >= ((IMartenSession)Session).Options.UpdateBatchSize)
        {
            startNewPage(Session);
        }
    }


    public ValueTask CloseSession()
    {
        return DisposeAsync();
    }

    protected void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        Queue.Complete();

        foreach (var page in _pages) page.ReleaseSession();

        _session?.Dispose();

        _session = null;
    }

    public async ValueTask<IMessageBatch> CurrentMessageBatch(DocumentSessionBase session)
    {
        if (_batch != null)
        {
            return _batch;
        }

        await _semaphore.WaitAsync(_token).ConfigureAwait(false);

        try
        {
            // Double-checked locking: another caller may have created the batch while we waited.
            // This check MUST live inside the try so the finally always releases the semaphore —
            // returning here without releasing leaks the semaphore and deadlocks every later caller
            // (the parallel event slices in a composite rebuild all park on WaitAsync forever).
            if (_batch != null)
            {
                return _batch;
            }

            _batch = await ((IMartenSession)_session).Options.Events.MessageOutbox.CreateBatch(session).ConfigureAwait(false);
            enlistMessageBatch();

            return _batch;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task SpinUpMessageBatchAsync(DocumentSessionBase session)
    {
        var sessionOptions = SessionOptions.ForDatabase(session.Database);
        sessionOptions.Tracking = DocumentTracking.None;

        var projectionSession = new ProjectionDocumentSession((DocumentStore)_session.DocumentStore, this, sessionOptions,
            ShardExecutionMode.Continuous);
        _batch = await ((IMartenSession)_session).Options.Events.MessageOutbox.CreateBatch(projectionSession).ConfigureAwait(false);
        enlistMessageBatch();
    }

    /// <summary>
    /// #5353: the message batch is NOT an ordinary <see cref="IChangeListener" /> on this batch. It
    /// used to be, which meant <see cref="PreUpdateAsync" /> fired its before-commit hook before a
    /// single one of the batch's pages had been executed -- so a daemon batch that then failed had
    /// already told its outbox the transaction was about to commit, exactly the inline-session
    /// defect #5353 describes. As a transaction participant it runs after the pages have succeeded
    /// and immediately before the COMMIT instead; the after-commit hook is fired explicitly from
    /// <see cref="PostUpdateAsync" />.
    /// </summary>
    private void enlistMessageBatch()
    {
        // Preserves the gate the listener path already had: no commit hooks on a rebuild, or on a
        // batch that carries no events.
        if (!ShouldApplyListeners) return;

        AddTransactionParticipant(new MessageBatchTransactionParticipant(_batch!, (IDocumentSession)_session,
            () => new UnitOfWork(_pages.SelectMany(x => x.Operations))));
    }
}
