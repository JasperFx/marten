#nullable enable
using System.Collections.Generic;
using Marten.Events.Dcb;

namespace Marten.Internal.Sessions;

public abstract partial class DocumentSessionBase
{
    // #5276: the rows FetchForWritingByTags captured are held here rather than queued into the unit
    // of work as they are read. The DCB boundary is a condition on an *append* -- a session that
    // reads a boundary, decides there is nothing to do, and saves has written nothing for the
    // condition to guard, so checking mt_dcb_tag_version for it would both fail a second no-op save
    // of the same boundary and hold row locks a concurrent session with events is waiting on.
    //
    // #5280: holding the rows rather than one operation per fetch is also what lets a save that read
    // the same row through two boundaries assert it once.
    private List<DcbTagVersionEntry>? _capturedDcbRows;

    // #5887: the producer-side bumps for the tags this save's events carry, collected across every
    // stream in the save. They go into the SAME operation as the boundary check, so every
    // mt_dcb_tag_version row the save touches is locked in one sorted pass. Two separately sorted
    // passes -- check first, bumps second -- let a save that checks row c and bumps row w deadlock
    // against one that checks w and bumps c.
    //
    // #6484: keyed by tenant as well -- the tenant of the stream whose events carry the tag. An append made
    // through ForTenant(...) is saved by this (parent) session, so the session's own tenant is not the events'.
    private List<DcbTagVersionBump>? _dcbVersionBumps;
    private HashSet<DcbTagVersionBump>? _dcbVersionBumpKeys;

    // #6035: the boundaries whose events the save has to count again, because a tag they read had no row.
    // Usually empty.
    private List<DcbBoundaryRead>? _capturedDcbReads;

    /// <remarks>
    /// #6484: a <see cref="NestedTenantSession" /> hands its boundaries to its parent, because the parent is the
    /// session that saves and queues the check. Each row carries the tenant the boundary was read for.
    /// </remarks>
    internal virtual void CaptureDcbBoundary(IReadOnlyList<DcbTagVersionEntry> rows, DcbBoundaryRead? read = null)
    {
        _capturedDcbRows ??= new List<DcbTagVersionEntry>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            _capturedDcbRows.Add(rows[i]);
        }

        if (read != null)
        {
            (_capturedDcbReads ??= []).Add(read);
        }
    }

    internal void CollectDcbVersionBump(string tagTable, string tagValue, string tenantId)
    {
        _dcbVersionBumpKeys ??= new HashSet<DcbTagVersionBump>();
        _dcbVersionBumps ??= new List<DcbTagVersionBump>();

        var bump = new DcbTagVersionBump(tagTable, tagValue, tenantId);
        if (_dcbVersionBumpKeys.Add(bump))
        {
            _dcbVersionBumps.Add(bump);
        }
    }

    /// <summary>
    /// Queue the one operation that maintains mt_dcb_tag_version for this save: the check of every
    /// boundary this session has read (provided the save has events to append) together with the
    /// producer-side bump of every tag the appended events carry. Called by
    /// <see cref="Marten.Events.EventGraph.ProcessEventsAsync" /> after the event appender has run.
    /// </summary>
    internal void QueueDcbTagVersionOperations()
    {
        var bumps = _dcbVersionBumps;
        var hasBumps = bumps is { Count: > 0 };

        // The overwhelming majority of saves never touch a DCB boundary or a tagged event, so this
        // returns before looking at the streams at all.
        if (_capturedDcbRows is not { Count: > 0 } && !hasBumps) return;

        var asserted = _capturedDcbRows is { Count: > 0 } && appendsEvents()
            ? _capturedDcbRows.ToArray()
            : null;

        if (asserted != null)
        {
            // The assertion sorts and de-duplicates the rows itself -- see #5280 -- and takes over
            // the bumps so all of the rows are locked in one order.
            QueueOperation(new DcbTagVersionAssertion(Options.EventGraph, asserted,
                hasBumps ? bumps!.ToArray() : [],
                _capturedDcbReads is { Count: > 0 } ? _capturedDcbReads.ToArray() : null));

            // #6491: the rows stay captured until the save commits (ForgetPendingDcbBoundaryAssertions). A failed
            // save takes this assertion back out of the unit of work, and a retry on the session has to check the
            // same boundary again rather than append without it.
        }
        else if (hasBumps)
        {
            QueueOperation(new DcbTagVersionBumpOperation(Options.EventGraph, bumps!.ToArray()));
        }

        forgetDcbVersionBumps();
    }

    private bool appendsEvents()
    {
        foreach (var stream in _workTracker.Streams)
        {
            if (stream.Events.Count > 0) return true;
        }

        return false;
    }

    private void forgetDcbVersionBumps()
    {
        _dcbVersionBumps?.Clear();
        _dcbVersionBumpKeys?.Clear();
    }

    /// <summary>
    /// Drop any boundary the session read but never appended to. A commit ends the unit of work the
    /// boundary was read for, so it must not outlive it: the retry idiom re-fetches the boundary
    /// after a no-op save, and the re-read row would otherwise be asserted twice.
    /// </summary>
    internal void ForgetPendingDcbBoundaryAssertions()
    {
        _capturedDcbRows?.Clear();
        _capturedDcbReads?.Clear();
        forgetDcbVersionBumps();
    }
}
