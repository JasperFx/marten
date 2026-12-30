#nullable enable
using System;
using System.Collections.Generic;
using Marten.Internal.Operations;
using Marten.Services;
using Weasel.Storage;

namespace Marten.Internal.Sessions;

/// <summary>
///     Decides whether a save can send its <c>COMMIT</c> in the same batch as its writes, which saves a network
///     round trip and holds the save's row locks for one round trip less.
/// </summary>
/// <remarks>
///     PostgreSQL skips the rest of a batch after the first error, so a <c>COMMIT</c> at the end of one only runs
///     when every statement before it succeeded. That is safe exactly when nothing in the save is refused by C#
///     code reading an answer, because by then the transaction is over. Anything not known to be safe keeps the
///     separate <c>COMMIT</c>.
/// </remarks>
internal static class CommitWithBatch
{
    // Weasel's document writes that read an answer (or ignore it) and never refuse the save because of it
    private static readonly HashSet<Type> s_neverRefuse =
    [
        typeof(UnversionedClosedShapeUpsertOperation<,>),
        typeof(UnversionedClosedShapeOverwriteOperation<,>),
        typeof(NumericClosedShapeOverwriteOperation<,>),
        typeof(OptimisticClosedShapeOverwriteOperation<,>)
    ];

    // These add a ConcurrencyException when no row comes back
    private static readonly HashSet<Type> s_refuseWithoutARow =
    [
        typeof(NumericClosedShapeUpsertOperation<,>),
        typeof(OptimisticClosedShapeUpsertOperation<,>)
    ];

    public static bool IsPossibleFor(IReadOnlyList<Weasel.Storage.IStorageOperation> operations)
    {
        if (operations.Count == 0) return false;

        var queuedSql = false;
        for (var i = 0; i < operations.Count; i++)
        {
            var operation = operations[i];

            if (operation is NoDataReturnedCall)
            {
                // Daemon progress writes compare the number of rows they changed in C#
                if (operation is AssertsOnCallback or IAssertsRecordsAffected) return false;

                queuedSql |= operation is QueuedSqlOperation;
                continue;
            }

            // marten#6502: queued SQL that returns rows ahead of an answer is refused by OperationPage, in C#
            if (queuedSql) return false;

            if (!isDecidedByServer(operation)) return false;
        }

        return true;
    }

    private static bool isDecidedByServer(Weasel.Storage.IStorageOperation operation)
    {
        if (operation is IServerDecidedOperation decided) return decided.CanDecideOnServer;

        var type = operation.GetType();
        if (!type.IsGenericType) return false;

        var definition = type.GetGenericTypeDefinition();
        if (s_neverRefuse.Contains(definition)) return true;
        if (!s_refuseWithoutARow.Contains(definition)) return false;

        // The numeric upsert's guard is "where ? = 0 or ...", so without a revision to check a row always comes back.
        // That is what an inline aggregate projection writes under a quick append, where the version isn't known yet.
        return operation is IRevisionedOperation revisioned &&
               (revisioned.IgnoreConcurrencyViolation ||
                (definition == typeof(NumericClosedShapeUpsertOperation<,>) && revisioned.Revision == 0));
    }

    public static void Prepare(IReadOnlyList<Weasel.Storage.IStorageOperation> operations)
    {
        for (var i = 0; i < operations.Count; i++)
        {
            if (operations[i] is IServerDecidedOperation decided) decided.DecideOnServer();
        }
    }
}
