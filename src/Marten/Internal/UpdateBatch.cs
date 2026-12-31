using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten.Internal.Operations;
using Marten.Internal.Sessions;
using Marten.Patching;

namespace Marten.Internal;

public class UpdateBatch: IUpdateBatch
{
    private readonly IList<Exception> _exceptions = new List<Exception>();
    private readonly IReadOnlyList<Weasel.Storage.IStorageOperation> _operations;

    public UpdateBatch(IReadOnlyList<Weasel.Storage.IStorageOperation> operations)
    {
        _operations = operations;
    }

    public string? TenantId { get; set; }

    public IReadOnlyList<Type> DocumentTypes()
    {
        return _operations.Select(x => x.DocumentType).Where(x => x != null).Distinct().ToList();
    }

    public Task PostUpdateAsync(IMartenSession session)
    {
        return Task.CompletedTask;
    }

    public Task PreUpdateAsync(IMartenSession session)
    {
        return Task.CompletedTask;
    }

    public IReadOnlyList<ITransactionParticipant> TransactionParticipants => [];

    public IReadOnlyList<OperationPage> BuildPages(IMartenSession session) => BuildPages(session, false);

    /// <param name="canCommitWithBatch">
    ///     Whether the session would let the page carry its own <c>COMMIT</c>: Marten owns the transaction, and
    ///     nothing has to run between the writes and the commit. The operations have the last word.
    /// </param>
    internal IReadOnlyList<OperationPage> BuildPages(IMartenSession session, bool canCommitWithBatch)
    {
        var operations = withoutEmptyPatches(_operations);

        // 9.0 (#4375): single-page fast path avoids allocating the iterator state machine
        // + intermediate List<OperationPage> for the common single-batch SaveChanges case.
        if (operations.Count == 0)
        {
            return Array.Empty<OperationPage>();
        }

        // marten#6564: with DecideConcurrencyChecksOnServer, refusals Marten would make in C# are raised by PostgreSQL
        var raiseRefusals = canCommitWithBatch && session.Options.Advanced.DecideConcurrencyChecksOnServer;

        if (operations.Count < ((IMartenSession)session).Options.UpdateBatchSize)
        {
            if (canCommitWithBatch && CommitWithBatch.IsPossibleFor(operations, raiseRefusals))
            {
                return new[] { OperationPage.ThatCommits(session, operations) };
            }

            return new[] { new OperationPage(session, operations) };
        }

        // marten#6564: the last page carries the COMMIT, which only runs if every page before it succeeded
        var lastPageCommits = raiseRefusals && CommitWithBatch.IsPossibleFor(operations, true);
        if (lastPageCommits) CommitWithBatch.Prepare(operations);

        return buildMultiplePages(session, operations, lastPageCommits);
    }

    /// <summary>
    ///     #6361: a <c>Patch&lt;T&gt;()</c> that never got an action writes nothing, and a page that starts a batch
    ///     command for it fails the whole save. Leave it out of the pages; it stays in the unit of work.
    /// </summary>
    private static IReadOnlyList<Weasel.Storage.IStorageOperation> withoutEmptyPatches(
        IReadOnlyList<Weasel.Storage.IStorageOperation> operations)
    {
        for (var i = 0; i < operations.Count; i++)
        {
            if (PatchOperation.WritesNothing(operations[i]))
            {
                return operations.Where(x => !PatchOperation.WritesNothing(x)).ToList();
            }
        }

        return operations;
    }

    private static List<OperationPage> buildMultiplePages(IMartenSession session,
        IReadOnlyList<Weasel.Storage.IStorageOperation> allOperations, bool lastPageCommits)
    {
        var batchSize = ((IMartenSession)session).Options.UpdateBatchSize;
        var pageCount = (allOperations.Count + batchSize - 1) / batchSize;
        var pages = new List<OperationPage>(pageCount);

        var count = 0;
        while (count < allOperations.Count)
        {
            var remaining = Math.Min(batchSize, allOperations.Count - count);
            var operations = new Weasel.Storage.IStorageOperation[remaining];
            for (int i = 0; i < remaining; i++)
            {
                operations[i] = allOperations[count + i];
            }

            var isLast = count + remaining >= allOperations.Count;
            pages.Add(isLast && lastPageCommits
                ? OperationPage.ThatCommits(session, operations, prepared: true)
                : new OperationPage(session, operations));

            count += batchSize;
        }

        return pages;
    }
}
