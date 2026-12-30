using System;

namespace Marten.Exceptions;

/// <summary>
///     The save's transaction committed, and reading what it returned failed afterwards. Never retried, because
///     the work is already in the database.
/// </summary>
internal sealed class CommittedSaveException: MartenException
{
    public CommittedSaveException(Exception innerException): base(
        "The database transaction was committed, but Marten failed while reading its results. The changes are saved: do not save them again.",
        innerException)
    {
    }
}
