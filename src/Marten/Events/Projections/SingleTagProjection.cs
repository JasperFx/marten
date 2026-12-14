#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace Marten.Events.Projections;

/// <summary>
///     jasperfx#1420: one document per value of the DCB tag type <typeparamref name="TTag" />, keyed by
///     <typeparamref name="TId" />, the simple value the tag wraps. Every event carrying a tag of that type folds into the
///     document the tag value names, whichever stream the event was appended to. Write <c>Apply</c> / <c>Create</c> /
///     <c>ShouldDelete</c> / <c>Evolve</c> as on any aggregation.
/// </summary>
/// <example>
///     <code>
/// // Room is keyed by the int inside its RoomNumber tag
/// public partial class RoomProjection : SingleTagProjection&lt;Room, RoomNumber, int&gt;
/// {
///     public Room Create(RoomBooked e) =&gt; new() { Nights = e.Nights };
///     public void Apply(RoomCleaned e, Room room) =&gt; room.Cleanings++;
/// }
/// </code>
/// </example>
/// <remarks>
///     <para>
///         A <see cref="MultiStreamProjection{TDoc,TId}" /> whose only grouping rule is <c>IdentityFromTag&lt;TTag&gt;()</c>,
///         declared here. The tag type has to be registered with <c>opts.Events.RegisterTagType&lt;TTag&gt;()</c>, an event
///         tagged with several values folds into each of their documents, and the async daemon can rebuild, park and
///         replay one document by its tag.
///     </para>
///     <para>
///         Rebuild one tag value's document with <see cref="AdvancedOperations.RebuildSingleTagAsync{T}" />.
///     </para>
///     <para>
///         Use <see cref="SingleTagProjection{TDoc,TTag}" /> when the document's identity is the tag itself, which Marten
///         only allows for a tag type that is a strong-typed identifier (a <c>struct</c>).
///     </para>
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2091",
    Justification = "Generic type arguments flow in from projection registration and are preserved by the trimmer at that boundary, as for MultiStreamProjection.")]
public class SingleTagProjection<TDoc, TTag, TId>: MultiStreamProjection<TDoc, TId>,
    ISingleTagProjection<IDocumentOperations>
    where TDoc : notnull
    where TTag : notnull
    where TId : notnull
{
    // Refuses a TId that is neither the tag nor the value it wraps
    private readonly SingleTagIdentity<TTag, TId> _identity = new();

    public SingleTagProjection()
    {
        IdentityFromTag<TTag>();
    }

    /// <inheritdoc />
    Type ISingleTagProjection.TagType => typeof(TTag);

    /// <inheritdoc />
    Type ISingleTagProjection.DocumentType => typeof(TDoc);

    /// <inheritdoc />
    Type ISingleTagProjection.IdentityType => typeof(TId);

    /// <inheritdoc />
    object ISingleTagProjection.ToIdentity(object tagValue) => _identity.ToIdentity(tagValue, Name);

    /// <inheritdoc />
    Task<ActionType> ISingleTagProjection<IDocumentOperations>.RebuildIdentityAsync(IDocumentOperations operations,
        string tenantId, object tagValue, IReadOnlyList<IEvent> events, CancellationToken cancellation)
        => RefoldIdentityAsync(operations, tenantId, _identity.ToIdentity(tagValue, Name), events, cancellation);
}

/// <summary>
///     jasperfx#1420: one document per value of the DCB tag type <typeparamref name="TTag" />, keyed by the tag itself
///     (a document with <c>public RoomNumber Id</c>). Every event carrying a tag of that type folds into the document the
///     tag value names, whichever stream the event was appended to.
/// </summary>
/// <remarks>
///     Marten's document identities are <c>int</c>, <c>long</c>, <c>Guid</c>, <c>string</c> or a strong-typed identifier,
///     which has to be a <c>struct</c>, so the tag type has to be one too. Use
///     <see cref="SingleTagProjection{TDoc,TTag,TId}" /> to key the document by the simple value a class tag wraps.
/// </remarks>
public class SingleTagProjection<TDoc, TTag>: SingleTagProjection<TDoc, TTag, TTag>
    where TDoc : notnull
    where TTag : notnull;

/// <summary>
///     jasperfx#1420: what <c>Snapshot&lt;T&gt;()</c> registers for a document marked
///     <see cref="AggregateByTagAttribute" />: the <see cref="SingleTagProjection{TDoc,TTag,TId}" /> closed over the
///     document's identity member, so the document folds itself from every event carrying its tag.
/// </summary>
internal static class AggregateByTagProjections
{
    internal static AggregateByTagAttribute? FindAttribute(Type documentType)
        => documentType.GetCustomAttribute<AggregateByTagAttribute>(false);

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Closes SingleTagProjection<,,> over the registered document type, as Snapshot<T>() closes SingleStreamProjection<,>. AOT consumers register projection types explicitly per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Document and tag types flow in from Snapshot<T>() / [AggregateByTag] and are preserved at the projection-registration boundary.")]
    internal static ProjectionBase Build(Type documentType, Type tagType, Type? identityType)
    {
        if (identityType == null)
        {
            // jasperfx#1420 lets a store key an identity-less [AggregateByTag] document by its tag. Every Marten document
            // needs an identity member, so Marten does not.
            throw new InvalidProjectionException(
                $"{documentType.FullNameInCode()} is marked [AggregateByTag(typeof({tagType.NameInCode()}))], but it has no identity member. "
                + $"Marten needs one on every document: add an 'Id' of the type {tagType.NameInCode()} wraps (or of {tagType.NameInCode()} itself, if it is a strong-typed identifier struct).");
        }

        identityType = Nullable.GetUnderlyingType(identityType) ?? identityType;

        try
        {
            return typeof(SingleTagProjection<,,>).CloseAndBuildAs<ProjectionBase>(documentType, tagType, identityType);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            // An identity that is neither the tag nor the simple value it wraps, refused by SingleTagIdentity
            throw new InvalidProjectionException(
                $"{documentType.FullNameInCode()} is marked [AggregateByTag(typeof({tagType.NameInCode()}))], so its identity "
                + $"has to be {tagType.FullNameInCode()} or the simple value it wraps, but it is {identityType.FullNameInCode()}. "
                + e.InnerException.Message);
        }
    }
}
