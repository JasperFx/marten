using System;
using System.Collections.Generic;
using System.Threading;
using Marten.Exceptions;

namespace Marten.Internal;

/// <remarks>
///     #6471: every member takes a lock, as Weasel's <c>StorageVersionTracker</c> does. The async daemon applies
///     several slices of a tenant group at once against one session, so a side effect that stores a versioned
///     document, or an identity-map read, can reach one tracker from two threads, and unsynchronized writes to a
///     <see cref="Dictionary{TKey,TValue}" /> can lose entries or corrupt it. The inner dictionaries handed out by
///     <see cref="ForType{TDoc,TId}" /> and <see cref="RevisionsFor{TDoc,TId}" /> are not guarded, as in Weasel.
/// </remarks>
public class VersionTracker: IVersionTracker
{
    private readonly Dictionary<Type, object> _byType = new();
    private readonly Lock _lock = new();

    /// <summary>
    ///     #6471: the lock every member takes, for <see cref="ByType" />'s internal callers.
    /// </summary>
    internal Lock SyncRoot => _lock;

    /// <summary>
    ///     #4947 -- exposed so that a nested ForTenant() session can alias the parent session's
    ///     version state for a tenancy-neutral document type instead of tracking its own copy.
    /// </summary>
    internal Dictionary<Type, object> ByType => _byType;

    public Dictionary<TId, long> RevisionsFor<TDoc, TId>() where TId : notnull
    {
        lock (_lock)
        {
            if (_byType.TryGetValue(typeof(TDoc), out var item))
            {
                if (item is Dictionary<TId, long> d)
                {
                    return d;
                }

                throw new DocumentIdTypeMismatchException(typeof(TDoc), typeof(TId));
            }

            var dict = new Dictionary<TId, long>();
            _byType[typeof(TDoc)] = dict;

            return dict;
        }
    }

    public Dictionary<TId, Guid> ForType<TDoc, TId>() where TId : notnull
    {
        lock (_lock)
        {
            if (_byType.TryGetValue(typeof(TDoc), out var item))
            {
                if (item is Dictionary<TId, Guid> d)
                {
                    return d;
                }

                throw new DocumentIdTypeMismatchException(typeof(TDoc), typeof(TId));
            }

            var dict = new Dictionary<TId, Guid>();
            _byType[typeof(TDoc)] = dict;

            return dict;
        }
    }

    public Guid? VersionFor<TDoc, TId>(TId id) where TId : notnull
    {
        lock (_lock)
        {
            if (_byType.TryGetValue(typeof(TDoc), out var item))
            {
                if (item is Dictionary<TId, Guid> dict)
                {
                    if (dict.TryGetValue(id, out var version))
                    {
                        return version;
                    }
                }

                return null;
            }

            return null;
        }
    }

    public long? RevisionFor<TDoc, TId>(TId id) where TId : notnull
    {
        lock (_lock)
        {
            if (_byType.TryGetValue(typeof(TDoc), out var item))
            {
                if (item is Dictionary<TId, long> dict)
                {
                    if (dict.TryGetValue(id, out var version))
                    {
                        return version;
                    }
                }

                return null;
            }

            return null;
        }
    }

    public void StoreVersion<TDoc, TId>(TId id, Guid guid) where TId : notnull
    {
        lock (_lock)
        {
            if (_byType.TryGetValue(typeof(TDoc), out var item))
            {
                if (item is Dictionary<TId, Guid> d)
                {
                    d[id] = guid;
                }
                else
                {
                    throw new DocumentIdTypeMismatchException(typeof(TDoc), typeof(TId));
                }
            }
            else
            {
                var dict = new Dictionary<TId, Guid> { [id] = guid };
                _byType.Add(typeof(TDoc), dict);
            }
        }
    }

    public void StoreRevision<TDoc, TId>(TId id, long revision) where TId : notnull
    {
        lock (_lock)
        {
            if (_byType.TryGetValue(typeof(TDoc), out var item))
            {
                if (item is Dictionary<TId, long> d)
                {
                    d[id] = revision;
                }
                else
                {
                    throw new DocumentIdTypeMismatchException(typeof(TDoc), typeof(TId));
                }
            }
            else
            {
                var dict = new Dictionary<TId, long> { [id] = revision };
                _byType.Add(typeof(TDoc), dict);
            }
        }
    }

    public void ClearVersion<TDoc, TId>(TId id) where TId : notnull
    {
        lock (_lock)
        {
            if (_byType.TryGetValue(typeof(TDoc), out var item))
            {
                if (item is Dictionary<TId, Guid> dict)
                {
                    dict.Remove(id);
                }
            }
        }
    }

    public void ClearRevision<TDoc, TId>(TId id) where TId : notnull
    {
        lock (_lock)
        {
            if (_byType.TryGetValue(typeof(TDoc), out var item))
            {
                if (item is Dictionary<TId, long> dict)
                {
                    dict.Remove(id);
                }
            }
        }
    }
}
