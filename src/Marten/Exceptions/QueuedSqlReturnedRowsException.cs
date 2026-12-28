#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Marten.Exceptions;

/// <summary>
///     Thrown by <c>SaveChangesAsync</c> when SQL queued with <c>QueueSqlCommand</c> returned rows ahead of a
///     statement whose answer Marten reads. Nothing in the batch was committed.
/// </summary>
/// <remarks>
///     <para>
///         Marten reads the answers of its own statements by their position in the batch, and a queued statement is
///         expected to return none. One that returns a result set, such as <c>select 1</c> or
///         <c>select pg_notify(...)</c>, moves every answer after it by one, so the next operation reads that row as
///         its own: an optimistic concurrency check could pass that should have failed (marten#6502).
///     </para>
///     <para>
///         Use a statement that returns nothing: <c>notify channel, 'payload'</c> rather than
///         <c>select pg_notify(...)</c>, a procedure run with <c>call</c> rather than a function run with
///         <c>select</c>, or an <c>insert</c>, <c>update</c> or <c>delete</c> without <c>returning</c>.
///     </para>
/// </remarks>
public class QueuedSqlReturnedRowsException: MartenException
{
    internal QueuedSqlReturnedRowsException(IReadOnlyList<string> statements, int surplus, Exception? inner = null): base(
        $"SQL queued with QueueSqlCommand must not return rows, but this batch returned {surplus} result set(s) more "
        + "than Marten's own statements, so the statements after it would have read the wrong answers (an optimistic "
        + "concurrency check among them). Nothing in this batch was committed. Use a statement that returns no rows, "
        + "such as NOTIFY instead of SELECT pg_notify(...), CALL of a procedure instead of SELECT of a function, or "
        + "no RETURNING clause. The queued SQL that can have returned rows: "
        + string.Join("; ", statements.Select(x => $"'{x}'")), inner!)
    {
        Statements = statements;
        SurplusResultSets = surplus;
    }

    /// <summary>The queued statements that can have returned the rows.</summary>
    public IReadOnlyList<string> Statements { get; }

    /// <summary>How many result sets the batch returned beyond those Marten's own statements declare.</summary>
    public int SurplusResultSets { get; }
}
