#nullable enable
using System.Collections.Generic;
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
///     code reading an answer, because by then the transaction is over. The decision per operation is Weasel's
///     <see cref="ServerDecidedBatch" /> (marten#6564): an operation leaves its refusals to PostgreSQL when it is a
///     <see cref="NoDataReturnedCall" /> or an <see cref="IServerDecidedOperation" /> that says so. With
///     <see cref="AdvancedOptions.DecideConcurrencyChecksOnServer" />, operations that refuse in C# (inserts,
///     updates, revisioned upserts, Rich appends to an existing stream) raise those refusals in SQL instead.
///     Anything not known to be safe keeps the separate <c>COMMIT</c>.
/// </remarks>
internal static class CommitWithBatch
{
    public static bool IsPossibleFor(IReadOnlyList<Weasel.Storage.IStorageOperation> operations, bool raiseRefusals)
    {
        if (operations.Count == 0) return false;

        var queuedSql = false;
        for (var i = 0; i < operations.Count; i++)
        {
            var operation = operations[i];

            // Daemon progress writes compare the number of rows they changed in C#
            if (operation is AssertsOnCallback or IAssertsRecordsAffected)
            {
                if (operation is not IServerDecidedOperation decided || !decided.CanDecideOnServer(raiseRefusals))
                {
                    return false;
                }

                continue;
            }

            // marten#6502: queued SQL that returns rows ahead of an answer is refused by OperationPage, in C#
            if (!ServerDecidedBatch.CanDecideOnServer(operation, raiseRefusals, ref queuedSql)) return false;
        }

        return true;
    }

    public static void Prepare(IReadOnlyList<Weasel.Storage.IStorageOperation> operations)
        => ServerDecidedBatch.Prepare(operations);
}
