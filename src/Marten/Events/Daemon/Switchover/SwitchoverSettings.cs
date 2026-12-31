#nullable enable
using System;
using ImTools;
using JasperFx.Core;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     marten#6519: the limits of a projection switchover, where a new copy of a projection's document table is built
///     beside the live one and then takes its place in one short transaction.
/// </summary>
/// <remarks>
///     Every limit ends the same way: the switch gives up, says why, and the live table is as it was. These are upper
///     limits. The switch divides the time it is given for all of it (<c>SwitchTimeout</c>, 60 seconds by default): half for
///     older transactions, up to three quarters for the locks, and the rest for moving the tables. So a shorter time there
///     shortens these as well.
/// </remarks>
public class SwitchoverSettings
{
    private int _lockAttempts = 20;
    private TimeSpan _lockTimeout = 200.Milliseconds();
    private TimeSpan _lockRetryDelay = 500.Milliseconds();
    private TimeSpan _olderTransactionTimeout = 30.Seconds();

    /// <summary>
    ///     How long the switch waits for transactions that began before the copy was finished. At the isolation levels
    ///     repeatable read and serializable such a transaction would find the new table empty, without an error.
    ///     Default is 30 seconds, and never more than half of the time for the whole switch. Transactions on a read replica
    ///     can't be seen from here and are not covered.
    /// </summary>
    public TimeSpan OlderTransactionTimeout
    {
        get => _olderTransactionTimeout;
        set => _olderTransactionTimeout = positiveOrZero(value, nameof(OlderTransactionTimeout));
    }

    /// <summary>
    ///     How long one attempt waits for the exclusive lock on the live table. Everybody who reads or writes the
    ///     table meanwhile waits behind it, so this is the longest stall one failed attempt causes. Default is 200
    ///     milliseconds.
    /// </summary>
    public TimeSpan LockTimeout
    {
        get => _lockTimeout;
        set
        {
            if (value < 1.Milliseconds())
            {
                // PostgreSQL reads a lock_timeout of 0 as "wait forever"
                throw new ArgumentOutOfRangeException(nameof(LockTimeout), value, "The lock timeout has to be at least one millisecond.");
            }

            _lockTimeout = value;
        }
    }

    /// <summary>
    ///     How many times the switch tries to get the exclusive lock before it gives up and reports who holds it.
    ///     Default is 20. It gives up sooner when three quarters of the time for the whole switch are over.
    /// </summary>
    public int LockAttempts
    {
        get => _lockAttempts;
        set
        {
            if (value < 1) throw new ArgumentOutOfRangeException(nameof(LockAttempts), value, "At least one attempt is needed.");
            _lockAttempts = value;
        }
    }

    /// <summary>
    ///     How long readers and writers have the table to themselves between two attempts. Default is 500 milliseconds.
    /// </summary>
    public TimeSpan LockRetryDelay
    {
        get => _lockRetryDelay;
        set => _lockRetryDelay = positiveOrZero(value, nameof(LockRetryDelay));
    }

    private ImHashMap<Type, bool> _ownSessions = ImHashMap<Type, bool>.Empty;

    /// <summary>
    ///     Allow a copy of a projection that is given a document store or a session of its own event store. By default such a
    ///     projection is refused: what it reads that way comes from the live tables, also while its copy is built, so the
    ///     copy could end up with wrong documents and nobody would notice. Only for a projection that doesn't read its own
    ///     documents, or those of another member of its composite, through it.
    /// </summary>
    public SwitchoverSettings AllowOwnSessions<TProjection>() => AllowOwnSessions(typeof(TProjection));

    /// <inheritdoc cref="AllowOwnSessions{TProjection}" />
    public SwitchoverSettings AllowOwnSessions(Type projectionType)
    {
        ArgumentNullException.ThrowIfNull(projectionType);
        _ownSessions = _ownSessions.AddOrUpdate(projectionType, true);
        return this;
    }

    internal bool MayUseOwnSessions(Type projectionType) => _ownSessions.TryFind(projectionType, out _);

    // The part of PostgreSQL's lock table one switch may take. Settable for the tests: reaching half of a real one takes
    // thousands of partitions
    internal double ShareOfTheLockTable { get; set; } = 0.5;

    private static TimeSpan positiveOrZero(TimeSpan value, string name)
        => value >= TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(name, value, "The value can't be negative.");
}
