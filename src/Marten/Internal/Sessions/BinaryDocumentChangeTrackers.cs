#nullable enable
using System;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using Marten.Metadata;
using Weasel.Storage;

namespace Marten.Internal.Sessions;

/// <summary>
///     #6351: the change-tracker list of a dirty-tracking session. Any tracker added for a document implementing
///     <see cref="IBinaryDocument" /> is wrapped in a <see cref="BinaryDocumentChangeTracker{T}" />, so a change
///     to the payload alone is saved too. Weasel's <see cref="ChangeTracker{T}" /> compares JSON, which never
///     carries the payload. Wrapping where trackers are added catches every source of them: the dirty-tracking
///     selectors on load and the re-baseline after a save, both of which construct their trackers in Weasel.
/// </summary>
internal sealed class BinaryDocumentChangeTrackers: Collection<IChangeTracker>
{
    protected override void InsertItem(int index, IChangeTracker item) => base.InsertItem(index, wrap(item));

    protected override void SetItem(int index, IChangeTracker item) => base.SetItem(index, wrap(item));

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Closes BinaryDocumentChangeTracker<T> over the runtime type of a document Marten already stores, which the AOT publishing guide roots; the same delegate-cached factory StoreObjects() uses (#4373).")]
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "BinaryDocumentChangeTracker<T> is a Marten type whose public constructor is always kept; closing it over a document type does not need anything from the document type's own constructors.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Closes BinaryDocumentChangeTracker<T> over the runtime type of a document Marten already stores, which is a reference type, so the instantiation shares canonical code; the same delegate-cached factory StoreObjects() uses (#4373).")]
    private static IChangeTracker wrap(IChangeTracker tracker)
    {
        if (tracker is IBinaryDocumentChangeTracker || tracker.Document is not IBinaryDocument)
        {
            return tracker;
        }

        return GenericFactoryCache.BuildAs<IChangeTracker>(
            typeof(BinaryDocumentChangeTracker<>),
            tracker.Document.GetType(),
            tracker,
            static closed => inner => (IChangeTracker)Activator.CreateInstance(closed, inner)!);
    }
}

internal interface IBinaryDocumentChangeTracker;

/// <summary>
///     #6351: a change tracker for an <see cref="IBinaryDocument" />: the JSON comparison of the tracker it wraps,
///     plus a comparison of <see cref="IBinaryDocument.BinaryData" /> against a copy taken when the document was
///     loaded or last saved.
/// </summary>
/// <remarks>
///     The baseline is a copy, not the array reference, so a payload changed in place is noticed. The cost is
///     a second copy of every payload a dirty-tracking session holds; a session that loads large payloads and
///     does not need automatic change detection should be a lightweight or identity-map session.
/// </remarks>
internal sealed class BinaryDocumentChangeTracker<T>: IChangeTracker, IBinaryDocumentChangeTracker where T : notnull
{
    private readonly IChangeTracker _inner;
    private readonly T _document;
    private byte[]? _baseline;

    public BinaryDocumentChangeTracker(IChangeTracker inner)
    {
        _inner = inner;
        _document = (T)inner.Document;
        _baseline = copyOfPayload();
    }

    public object Document => _inner.Document;

    public bool DetectChanges(IStorageSession session, [NotNullWhen(true)] out Weasel.Storage.IStorageOperation? operation)
    {
        // A JSON change writes the whole row, payload included
        if (_inner.DetectChanges(session, out operation))
        {
            return true;
        }

        var current = ((IBinaryDocument)_document).BinaryData;
        if (current is null ? _baseline is null : _baseline is not null && current.AsSpan().SequenceEqual(_baseline))
        {
            operation = null;
            return false;
        }

        // The same choice ChangeTracker<T> makes for a JSON change
        var storage = session.Database.Providers.StorageFor<T>().DirtyTracking;
        operation = session.Concurrency == ConcurrencyChecks.Disabled
                    && (storage.UseOptimisticConcurrency || storage.UseNumericRevisions)
            ? storage.Overwrite(_document, session, session.TenantId)
            : storage.Upsert(_document, session, session.TenantId);

        return true;
    }

    public void Reset(IStorageSession session)
    {
        _inner.Reset(session);
        _baseline = copyOfPayload();
    }

    private byte[]? copyOfPayload() => (byte[]?)((IBinaryDocument)_document).BinaryData?.Clone();
}
