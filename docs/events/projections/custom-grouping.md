---
description: "Group events in a Marten multi-stream projection when the event does not carry the id of the document it updates."
---

# Custom Grouping

A [multi-stream projection](/events/projections/multi-stream-projections) needs to know which document each event belongs to.
If the event carries that id, use `Identity()` or `Identities()`. This page covers the cases where it doesn't.

## Custom Grouper

::: warning
If your grouping logic requires you to access the aggregate view itself, `MultiStreamProjection` **will not function correctly**
because of operation ordering (grouping happens in parallel to building projection views as a performance optimization). If
your grouping logic does require loading the actual aggregate documents, you need to author a custom implementation of the raw
`IProjection` interface.
:::

As simpler mechanism to group events to aggregate documents is to supply a custom `IAggregateGrouper<TId>` as shown below:

<!-- snippet: sample_view-projection-custom-grouper-with-querysession -->
<a id='snippet-sample_view-projection-custom-grouper-with-querysession'></a>
```cs
public class LicenseFeatureToggledEventGrouper: IAggregateGrouper<Guid>
{
    public async Task Group(IQuerySession session, IReadOnlyList<IEvent> events, IEventGrouping<Guid> grouping)
    {
        var licenseFeatureTogglesEvents = events
            .OfType<IEvent<LicenseFeatureToggled>>()
            .ToList();

        if (!licenseFeatureTogglesEvents.Any())
        {
            return;
        }

        // TODO -- let's build more samples first, but see if there's a useful
        // pattern for the next 3/4 operations later
        var licenseIds = licenseFeatureTogglesEvents
            .Select(e => e.Data.LicenseId)
            .ToList();

        var result = await session.Query<UserFeatureToggles>()
            .Where(x => licenseIds.Contains(x.LicenseId))
            .Select(x => new {x.Id, x.LicenseId})
            .ToListAsync();

        var streamIds = (IDictionary<Guid, List<Guid>>)result.GroupBy(ks => ks.LicenseId, vs => vs.Id)
            .ToDictionary(ks => ks.Key, vs => vs.ToList());

        grouping.AddEvents<LicenseFeatureToggled>(e => streamIds[e.LicenseId], licenseFeatureTogglesEvents);
    }

}

// projection with documentsession
public partial class UserFeatureTogglesProjection: MultiStreamProjection<UserFeatureToggles, Guid>
{
    public UserFeatureTogglesProjection()
    {
        Identity<UserRegistered>(@event => @event.UserId);
        Identity<UserLicenseAssigned>(@event => @event.UserId);

        CustomGrouping(new LicenseFeatureToggledEventGrouper());
    }

    public void Apply(UserRegistered @event, UserFeatureToggles view)
    {
        view.Id = @event.UserId;
    }

    public void Apply(UserLicenseAssigned @event, UserFeatureToggles view)
    {
        view.LicenseId = @event.LicenseId;
    }

    public void Apply(LicenseFeatureToggled @event, UserFeatureToggles view)
    {
        view.FeatureToggles.Add(@event.FeatureToggleName);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/custom_grouper_with_document_session.cs#L18-L78' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-projection-custom-grouper-with-querysession' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Grouping events when the aggregate id is not on the event

It is very common that follow up events do not carry the id of the document you want to update. This can happen when:

- the initial event in a single stream still contains enough information to determine the multi stream group key
- later events in that same single stream no longer carry that information, even though they still need to update the same projected document

Below are four practical patterns to group events into the right `MultiStreamProjection` document without falling back to a full custom `IProjection`.

### Pattern 1, resolve the aggregate id through an inline lookup projection

Use this when events have a stable single stream identifier, but do not carry the multi stream aggregate id.

The idea is:

1. An inline single stream projection maintains a lookup document, or a flat table, that maps from the single stream id to the aggregate id
2. A custom `IAggregateGrouper` batches lookups for a range of events, then assigns those events to the right aggregate id

::: tip
Register the lookup projection as inline so the mapping is available when the async multi stream projection is grouping events.
:::

#### Example

Events are produced per external account, and an admin can link that external account to a billing customer later.

<!-- snippet: sample_external-account-link-events -->
<a id='snippet-sample_external-account-link-events'></a>
```cs
public interface IExternalAccountEvent
{
    string ExternalAccountId { get; }
}

public record CustomerRegistered(Guid CustomerId, string DisplayName);

public record CustomerLinkedToExternalAccount(Guid CustomerId, string ExternalAccountId);

public record ShippingLabelCreated(string ExternalAccountId): IExternalAccountEvent;

public record TrackingItemSeen(string ExternalAccountId, string Mode): IExternalAccountEvent;
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L19-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link-events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Lookup document projected per external account:

<!-- snippet: sample_external-account-link -->
<a id='snippet-sample_external-account-link'></a>
```cs
public class ExternalAccountLink
{
    public required string Id { get; set; } // ExternalAccountId
    public required Guid CustomerId { get; set; }
}

public partial class ExternalAccountLinkProjection: SingleStreamProjection<ExternalAccountLink, string>
{
    public void Apply(CustomerLinkedToExternalAccount e, ExternalAccountLink link)
    {
        link.Id = e.ExternalAccountId;
        link.CustomerId = e.CustomerId;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L36-L53' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Custom grouper that resolves `CustomerId` in bulk per event range:

<!-- snippet: sample_external-account-link-grouper -->
<a id='snippet-sample_external-account-link-grouper'></a>
```cs
public class ExternalAccountToCustomerGrouper: IAggregateGrouper<Guid>
{
    public async Task Group(IQuerySession session, IReadOnlyList<IEvent> events, IEventGrouping<Guid> grouping)
    {
        var usageEvents = events
            .Where(e => e.Data is IExternalAccountEvent)
            .ToList();

        if (usageEvents.Count == 0) return;

        var externalIds = usageEvents
            .Select(e => ((IExternalAccountEvent)e.Data).ExternalAccountId)
            .Distinct()
            .ToList();

        var links = await session.Query<ExternalAccountLink>()
            .Where(x => externalIds.Contains(x.Id))
            .Select(x => new { x.Id, x.CustomerId })
            .ToListAsync();

        var map = links.ToDictionary(x => x.Id, x => x.CustomerId!);

        foreach (var @event in usageEvents)
        {
            var externalId = ((IExternalAccountEvent)@event.Data).ExternalAccountId;

            if (map.TryGetValue(externalId, out var customerId))
                grouping.AddEvent(customerId, @event);
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L55-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link-grouper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The multi stream projection stays focused on applying events:

<!-- snippet: sample_external-account-link-multi-stream-projection -->
<a id='snippet-sample_external-account-link-multi-stream-projection'></a>
```cs
public class CustomerBillingMetrics
{
    public Guid Id { get; set; }
    public int ShippingLabels { get; set; }
    public int TrackingEvents { get; set; }
    public HashSet<string> ModesSeen { get; set; } = [];
}

public partial class CustomerBillingProjection: MultiStreamProjection<CustomerBillingMetrics, Guid>
{
    public CustomerBillingProjection()
    {
        // notice you can mix custom grouping and Identity<T>(...)
        Identity<CustomerRegistered>(e => e.CustomerId);
        CustomGrouping(new ExternalAccountToCustomerGrouper());
    }

    public CustomerBillingMetrics Create(CustomerRegistered e)
        => new() { Id = e.CustomerId };

    public void Apply(CustomerBillingMetrics view, ShippingLabelCreated _)
        => view.ShippingLabels++;

    public void Apply(CustomerBillingMetrics view, TrackingItemSeen e)
    {
        view.TrackingEvents++;
        view.ModesSeen.Add(e.Mode);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L91-L123' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link-multi-stream-projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Registration:

<!-- snippet: sample_external-account-link-lookup-registration -->
<a id='snippet-sample_external-account-link-lookup-registration'></a>
```cs
opts.Projections.Add<ExternalAccountLinkProjection>(ProjectionLifecycle.Inline);
opts.Projections.Add<CustomerBillingProjection>(ProjectionLifecycle.Async);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L129-L134' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link-lookup-registration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Pattern 2, keep the linked single stream ids on the projected document, then query by containment

::: danger
**Not recommended.** This pattern is racy under the async projection lifecycle.

If a link event (for example `CustomerLinkedToExternalAccount`) and a usage event
(for example `ShippingLabelCreated`) land in the **same** `SaveChangesAsync` batch,
the custom grouper queries `CustomerBillingMetrics.LinkedExternalAccounts` before
the link event has been applied to the aggregate in that batch cycle. The containment
query returns nothing, the usage event is silently dropped, and no exception is raised.

This is the same failure mode the general warning in [Custom Grouper](#custom-grouper)
describes: *"If your grouping logic requires you to access the aggregate view itself,
`MultiStreamProjection` will not function correctly."* Pattern 2 violates that rule by querying
the projection being built.

If you must keep this shape (because you genuinely need the bounded linked-id list
on the projected document), the grouper has to be coded defensively:

1. Scan the current batch's `IReadOnlyList<IEvent>` for in-flight link events and seed
   an in-memory lookup from those first.
2. Then query the projected document (or a dedicated lookup) to cover links committed
   by an earlier batch.
3. Keep a grouper-instance or tenant-scoped cache of resolved links to avoid repeating
   the DB lookup across every daemon cycle.

That is essentially [Pattern 4](#pattern-4-batch-aware-grouper-with-in-memory-lookup-plus-db-fallback)
— so prefer Pattern 4 outright.
:::

Use this pattern only when all three of the following hold:

- The number of linked ids per aggregate stays small.
- The link event is guaranteed to precede the first usage event by at least one
  async daemon batch cycle (the link is "committed before usage").
- You cannot use Pattern 1 or Pattern 4.

#### Example

<!-- snippet: sample_external-account-link-id-list-grouper -->
<a id='snippet-sample_external-account-link-id-list-grouper'></a>
```cs
public class CustomerBillingMetrics
{
    public Guid Id { get; set; }
    public List<string> LinkedExternalAccounts { get; set; } = new();

    public int ShippingLabels { get; set; }
}

public partial class CustomerBillingProjection: MultiStreamProjection<CustomerBillingMetrics, Guid>
{
    public CustomerBillingProjection()
    {
        Identity<CustomerRegistered>(e => e.CustomerId);
        Identity<CustomerLinkedToExternalAccount>(e => e.CustomerId);

        CustomGrouping(async (session, events, grouping) =>
        {
            var labelEvents = events
                .OfType<IEvent<ShippingLabelCreated>>()
                .ToList();

            if (labelEvents.Count == 0) return;

            var externalIds = labelEvents
                .Select(x => x.Data.ExternalAccountId)
                .Distinct()
                .ToList();

            var owners = await session.Query<CustomerBillingMetrics>()
                .Where(x => x.LinkedExternalAccounts.Any(id => externalIds.Contains(id)))
                .Select(x => new { x.Id, x.LinkedExternalAccounts })
                .ToListAsync();

            var map = owners
                .SelectMany(o => o.LinkedExternalAccounts.Select(id => new { ExternalId = id, CustomerId = o.Id }))
                .ToDictionary(x => x.ExternalId, x => x.CustomerId);

            foreach (var e in labelEvents)
            {
                if (map.TryGetValue(e.Data.ExternalAccountId, out var customerId))
                    grouping.AddEvent(customerId, e);
            }
        });
    }

    public CustomerBillingMetrics Create(CustomerRegistered e)
        => new() { Id = e.CustomerId };

    public void Apply(CustomerBillingMetrics view, CustomerLinkedToExternalAccount e)
    {
        if (!view.LinkedExternalAccounts.Contains(e.ExternalAccountId))
            view.LinkedExternalAccounts.Add(e.ExternalAccountId);
    }

    public void Apply(CustomerBillingMetrics view, ShippingLabelCreated _)
        => view.ShippingLabels++;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L141-L200' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link-id-list-grouper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Pattern 4, batch-aware grouper with in-memory lookup plus DB fallback

Use this as the general-purpose fix for the same-batch race that breaks Pattern 2
and is only accidentally avoided by Pattern 1. It is the recommended shape whenever
link events and usage events can appear in a single `SaveChangesAsync` batch.

The idea is:

1. The grouper scans the current batch's `IReadOnlyList<IEvent>` for in-flight link
   events first, seeding an in-memory map from external id to aggregate id.
2. For any usage events whose external id is not in the map, the grouper queries
   a dedicated lookup document (the same one Pattern 1 uses) to pick up links
   committed by an earlier batch.
3. A grouper-instance cache (a `ConcurrentDictionary`, or equivalent) avoids
   repeating the DB lookup for external ids that have already been resolved.

Step 1 is what makes the pattern safe under same-batch ordering: by the time the
DB is consulted, any links sharing the batch have already been recorded in the
in-memory map.

#### Example

Events and the inline lookup projection are identical to Pattern 1 (`CustomerRegistered`,
`CustomerLinkedToExternalAccount`, `ShippingLabelCreated`, plus `ExternalAccountLink` /
`ExternalAccountLinkProjection`). Only the grouper and its registration differ:

<!-- snippet: sample_batch-aware-grouper -->
<a id='snippet-sample_batch-aware-grouper'></a>
```cs
public class CustomerBillingMetrics
{
    public Guid Id { get; set; }
    public int ShippingLabels { get; set; }
}

public class ExternalAccountLink
{
    public required string Id { get; set; }
    public required Guid CustomerId { get; set; }
}

public partial class ExternalAccountLinkProjection: SingleStreamProjection<ExternalAccountLink, string>
{
    public void Apply(CustomerLinkedToExternalAccount e, ExternalAccountLink link)
    {
        link.Id = e.ExternalAccountId;
        link.CustomerId = e.CustomerId;
    }
}

/// <summary>
/// Batch-aware grouper: consults in-batch link events first, then falls back to
/// a DB lookup for any external ids still unresolved. Maintains a small
/// grouper-instance cache to avoid repeated DB round-trips across daemon cycles.
/// </summary>
public class BatchAwareExternalAccountGrouper: IAggregateGrouper<Guid>
{
    private readonly ConcurrentDictionary<string, Guid> _cache = new();

    public async Task Group(IQuerySession session, IReadOnlyList<IEvent> events, IEventGrouping<Guid> grouping)
    {
        // events is now IReadOnlyList<IEvent> per jasperfx#201 — drop the
        // defensive materialize-or-ToList() that used to be required when
        // the parameter was a bare IEnumerable<IEvent>.
        var labelEvents = events.OfType<IEvent<ShippingLabelCreated>>().ToList();
        if (labelEvents.Count == 0) return;

        // 1) Pick up any link events that share THIS batch.
        foreach (var linkEvent in events.OfType<IEvent<CustomerLinkedToExternalAccount>>())
        {
            _cache[linkEvent.Data.ExternalAccountId] = linkEvent.Data.CustomerId;
        }

        // 2) For any external ids still unresolved, query the lookup table.
        var unresolved = labelEvents
            .Select(x => x.Data.ExternalAccountId)
            .Distinct()
            .Where(id => !_cache.ContainsKey(id))
            .ToList();

        if (unresolved.Count > 0)
        {
            var links = await session.Query<ExternalAccountLink>()
                .Where(x => unresolved.Contains(x.Id))
                .Select(x => new { x.Id, x.CustomerId })
                .ToListAsync();

            foreach (var link in links)
            {
                _cache[link.Id] = link.CustomerId;
            }
        }

        // 3) Route each usage event to the matching customer id.
        foreach (var e in labelEvents)
        {
            if (_cache.TryGetValue(e.Data.ExternalAccountId, out var customerId))
            {
                grouping.AddEvent(customerId, e);
            }
        }
    }
}

public partial class CustomerBillingProjection: MultiStreamProjection<CustomerBillingMetrics, Guid>
{
    public CustomerBillingProjection()
    {
        Identity<CustomerRegistered>(e => e.CustomerId);
        CustomGrouping(new BatchAwareExternalAccountGrouper());
    }

    public CustomerBillingMetrics Create(CustomerRegistered e) => new() { Id = e.CustomerId };

    public void Apply(CustomerBillingMetrics view, ShippingLabelCreated _) => view.ShippingLabels++;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L220-L310' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_batch-aware-grouper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register the lookup projection inline and the multi-stream projection async, exactly
as in Pattern 1:

```cs
opts.Projections.Add<ExternalAccountLinkProjection>(ProjectionLifecycle.Inline);
opts.Projections.Add<CustomerBillingProjection>(ProjectionLifecycle.Async);
```

::: tip
The grouper-instance cache is safe because `IAggregateGrouper<TId>` is kept alive
for the lifetime of the projection registration. It will, however, grow without
bound in long-running processes if every external id is unique. Either add an LRU
eviction policy, or reset the cache periodically, if that matters for your workload.
:::

### Pattern 3, emit a derived event that contains the group key, using live aggregation plus the aggregate handler workflow

Use this when you only know enough information near the end of a process, and earlier events should not affect the multi stream read model yet.

The idea is:

1. Let fine grained events flow into their natural single stream
2. On a terminal command, load the current aggregate state, compute what you need
3. Return one derived event that contains the aggregate id plus the computed metrics
4. The multi stream projection becomes a simple `Identity` projection on that derived event

#### Example

Fine grained events:

<!-- snippet: sample_shipment-events -->
<a id='snippet-sample_shipment-events'></a>
```cs
public record ShipmentStarted(string ExternalAccountId, Guid CustomerId);

public record ItemScanned(string ItemId);

public record ShipmentCompleted;

public record ShipmentBilled(Guid CustomerId, Guid ShipmentId, int UniqueItems);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L315-L329' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shipment-events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Live aggregate state:

<!-- snippet: sample_shipment -->
<a id='snippet-sample_shipment'></a>
```cs
public class Shipment
{
    public required string ExternalAccountId { get; set; }
    public required Guid CustomerId { get; set; }
    public HashSet<string> Items { get; set; } = [];

    public Shipment Create(ShipmentStarted e) => new()
    {
        ExternalAccountId = e.ExternalAccountId, CustomerId = e.CustomerId
    };

    public void Apply(ItemScanned e) => Items.Add(e.ItemId);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L331-L347' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shipment' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Derived event that is projection friendly (includes `CustomerId` again):

<!-- snippet: sample_shipment-events-billed -->
<a id='snippet-sample_shipment-events-billed'></a>
```cs
public record ShipmentBilled(Guid CustomerId, Guid ShipmentId, int UniqueItems);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L323-L327' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shipment-events-billed' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Command endpoint using the aggregate handler workflow, Wolverine loads the aggregate for you, you return the event, Wolverine appends it to the same stream:

```cs
public record CompleteShipment(int Version);

public static class CompleteShipmentEndpoint
{
    [WolverinePost("/api/shipments/{shipmentId:guid}/complete")]
    public static ShipmentBilled Post(CompleteShipment command, Guid shipmentId, [WriteAggregate] Shipment shipment)
    {
        return new ShipmentBilled(shipment.CustomerId, shipmentId, shipment.Items.Count);
    }
}
```

Now the multi stream projection is straightforward:

<!-- snippet: sample_shipment-events-multi-stream-projection -->
<a id='snippet-sample_shipment-events-multi-stream-projection'></a>
```cs
public class CustomerBillingMetrics
{
    public required Guid Id { get; set; } // CustomerId
    public required int Shipments { get; set; }
    public required int Items { get; set; }
}

public partial class CustomerBillingProjection: MultiStreamProjection<CustomerBillingMetrics, Guid>
{
    public CustomerBillingProjection()
    {
        Identity<ShipmentBilled>(e => e.CustomerId);
    }

    public CustomerBillingMetrics Create(ShipmentBilled e)
        => new() { Id = e.CustomerId, Shipments = 1, Items = e.UniqueItems };

    public void Apply(CustomerBillingMetrics view, ShipmentBilled e)
    {
        view.Shipments++;
        view.Items += e.UniqueItems;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L349-L375' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shipment-events-multi-stream-projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
This style matches the [Wolverine aggregate handler workflow](https://wolverinefx.net/tutorials/cqrs-with-marten.html#appending-events-to-an-existing-stream) section about appending events by returning them from your endpoint or handler.
:::
