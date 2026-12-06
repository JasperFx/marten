#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Marten.Events;

/// <summary>
/// A rule that derives DCB tags from an event's own data. Registered with
/// <see cref="JasperFx.Events.EventRegistry.TagWith{TEvent}"/> or <see cref="JasperFx.Events.EventRegistry.TagEventsBy"/>.
/// </summary>
/// <remarks>
/// #6225: the rules themselves are JasperFx.Events' <see cref="JasperFx.Events.Tags.IEventTagRule" /> since JasperFx
/// 3.21.0. This interface stays as Marten's view of them, through <see cref="EventGraph.TagRules" />.
/// </remarks>
public interface IEventTagRule
{
    /// <summary>What the rule applies to, for error messages.</summary>
    string Description { get; }

    /// <summary>The tags for this event. Empty when the rule does not apply to it.</summary>
    IEnumerable<object?> Resolve(object eventData);
}

/// <summary>
/// #6225: Marten's view of a shared <see cref="JasperFx.Events.Tags.IEventTagRule" />, for
/// <see cref="EventGraph.TagRules" />.
/// </summary>
internal sealed class SharedEventTagRule: IEventTagRule
{
    private readonly JasperFx.Events.Tags.IEventTagRule _inner;

    public SharedEventTagRule(JasperFx.Events.Tags.IEventTagRule inner)
    {
        _inner = inner;
    }

    public string Description => _inner.Description;

    public IEnumerable<object?> Resolve(object eventData) => _inner.Resolve(eventData);
}
