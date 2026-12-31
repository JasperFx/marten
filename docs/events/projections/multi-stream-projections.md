---
description: "Build documents from the events of many streams with Marten, including grouping and fan out rules."
---

# Multi-Stream Projections

::: warning
**We recommend registering Multi-Stream Projections as async.** Every registration names its lifecycle, and `Async` is the safe choice for a multi-stream projection because under heavy load you can easily have contention between requests that effectively stomps over previous updates and leads to apparent "event skipping" and invalid results. Still, you can register them `Inline` if you're aware of that tradeoff.

**Registering projection as async means that it requires running the
[Async Daemon](/events/async-daemon/) as hosted service.**

If you have Multi-Stream Projections registered as async and Async Daemon is not running, then projection won't be processed. Marten will issue a warning in logs during startup in case of such a mismatch.
:::

Multi stream projections are designed to handle multi-stream projections where a view is aggregated over events between streams. The `MultiStreamProjection<TDoc, TId>`
base class shares the same method conventions and inline event handling as [Single Stream Projection](/events/projections/aggregate-projections), but allows
the user to specify how events apply to aggregated views in ways besides the simple aggregation by stream model.

For simple event to aggregate groupings, you can use the:

- `Identity<TEvent>(Func<TEvent, TId> func)` method to assign an incoming event to a single aggregate by the aggregate id. Do note that this method works
  with common base classes or common interfaces so you don't have to specify this for every single event type
- `Identities<TEvent>(Func<TEvent, IReadOnlyList<TId>> identitiesFunc)` method to assign an incoming event to multiple aggregates
- `IdentityFromStream<TEvent>()` to group an event by the stream it was appended to. Prefer it to `Identity<TEvent>(e => e.StreamId)`, for the reason below
- `IdentityFromTag<TTag>()` to group events by a stored [DCB tag](/events/dcb). We recommend it over `Identity()` delegates where it fits, for the same reason. See [Grouping by DCB Tags](#grouping-by-dcb-tags) below and [Grouping by Tags](/events/projections/grouping-by-tags)
- For grouping rules that fall outside those methods, `CustomGrouping()`, either with a custom `IAggregateGrouper<TId>` or with a
  `Func<IQuerySession, IReadOnlyList<IEvent>, IEventGrouping<TId>, Task>`, sorts events into aggregate groups of events by aggregate id.
  See [Custom Grouper](/events/projections/custom-grouping#custom-grouper)

These options are additive, so one projection can combine them for different event types. A custom grouping can use
additional information in the underlying Marten database.

More on multi-stream projections:

- [Multi-Stream Projection Recipes](/events/projections/multi-stream-recipes): one global document, events that cover a range of documents, and documents per time period
- [Custom Grouping](/events/projections/custom-grouping): what to do when an event doesn't carry the id of the document it belongs to
- [Fanning Out Events](/events/projections/fan-out): apply the items inside one event as separate events

Jumping right into an example, having defined events and views as:

<!-- snippet: sample_view-projection-test-classes -->
<a id='snippet-sample_view-projection-test-classes'></a>
```cs
public interface IUserEvent
{
    Guid UserId { get; }
}

// License events
public class LicenseCreated
{
    public Guid LicenseId { get; }

    public string Name { get; }

    public LicenseCreated(Guid licenseId, string name)
    {
        LicenseId = licenseId;
        Name = name;
    }
}

public class LicenseFeatureToggled
{
    public Guid LicenseId { get; }

    public string FeatureToggleName { get; }

    public LicenseFeatureToggled(Guid licenseId, string featureToggleName)
    {
        LicenseId = licenseId;
        FeatureToggleName = featureToggleName;
    }
}

public class LicenseFeatureToggledOff
{
    public Guid LicenseId { get; }

    public string FeatureToggleName { get; }

    public LicenseFeatureToggledOff(Guid licenseId, string featureToggleName)
    {
        LicenseId = licenseId;
        FeatureToggleName = featureToggleName;
    }
}

// User Groups events

public class UserGroupCreated
{
    public Guid GroupId { get; }

    public string Name { get; }

    public UserGroupCreated(Guid groupId, string name)
    {
        GroupId = groupId;
        Name = name;
    }
}

public class SingleUserAssignedToGroup : IUserEvent
{
    public Guid GroupId { get; }

    public Guid UserId { get; }

    public SingleUserAssignedToGroup(Guid groupId, Guid userId)
    {
        GroupId = groupId;
        UserId = userId;
    }
}

public class MultipleUsersAssignedToGroup
{
    public Guid GroupId { get; }

    public List<Guid> UserIds { get; }

    public MultipleUsersAssignedToGroup(Guid groupId, List<Guid> userIds)
    {
        GroupId = groupId;
        UserIds = userIds;
    }
}

// User Events
public class UserRegistered : IUserEvent
{
    public Guid UserId { get; }

    public string Email { get; }

    public UserRegistered(Guid userId, string email)
    {
        UserId = userId;
        Email = email;
    }
}

public class UserLicenseAssigned
{
    public Guid UserId { get; }

    public Guid LicenseId { get; }

    public UserLicenseAssigned(Guid userId, Guid licenseId)
    {
        UserId = userId;
        LicenseId = licenseId;
    }
}

public class UserFeatureToggles
{
    public Guid Id { get; set; }

    public Guid LicenseId { get; set; }

    public List<string> FeatureToggles { get; set; } = new();
}

public class UserGroupsAssignment
{
    public Guid Id { get; set; }

    public List<Guid> Groups { get; set; } = new();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/TestClasses.cs#L6-L138' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-projection-test-classes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Simple Event to Single Cross-Stream Projection

Here's a simple example of creating an aggregated view by user id:

<!-- snippet: sample_view-projection-simple -->
<a id='snippet-sample_view-projection-simple'></a>
```cs
public partial class UserGroupsAssignmentProjection: MultiStreamProjection<UserGroupsAssignment, Guid>
{
    public UserGroupsAssignmentProjection()
    {
        // This is just specifying the aggregate document id
        // per event type. This assumes that each event
        // applies to only one aggregated view document
        Identity<UserRegistered>(x => x.UserId);
        Identity<SingleUserAssignedToGroup>(x => x.UserId);
    }

    public void Apply(UserRegistered @event, UserGroupsAssignment view)
        => view.Id = @event.UserId;

    public void Apply(SingleUserAssignedToGroup @event, UserGroupsAssignment view)
        => view.Groups.Add(@event.GroupId);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/simple_multi_stream_projection.cs#L11-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-projection-simple' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that the primary difference between this and `SingleStreamProjection<TDoc, TId>` is the calls to `Identity<TEvent>()` to specify how the events are grouped
into separate aggregates across streams. We can also do the equivalent of the code above by using a common interface `IUserEvent` on the event types
we care about and use this:

<!-- snippet: sample_view-projection-simple-2 -->
<a id='snippet-sample_view-projection-simple-2'></a>
```cs
public partial class UserGroupsAssignmentProjection2: MultiStreamProjection<UserGroupsAssignment, Guid>
{
    public UserGroupsAssignmentProjection2()
    {
        // This is just specifying the aggregate document id
        // per event type. This assumes that each event
        // applies to only one aggregated view document

        // The easiest possible way to do this is to use
        // a common interface or base type, and specify
        // the identity rule on that common type
        Identity<IUserEvent>(x => x.UserId);
    }

    public void Apply(UserRegistered @event, UserGroupsAssignment view)
        => view.Id = @event.UserId;

    public void Apply(SingleUserAssignedToGroup @event, UserGroupsAssignment view)
        => view.Groups.Add(@event.GroupId);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/simple_multi_stream_projection.cs#L32-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-projection-simple-2' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

As of Marten V7, you can also use `IEvent` metadata as part of creating the identity rules as shown in this example:

<!-- snippet: sample_using_ievent_for_document_identity_in_projections -->
<a id='snippet-sample_using_ievent_for_document_identity_in_projections'></a>
```cs
public partial class CustomerInsightsProjection : MultiStreamProjection<CustomerInsightsResponse, string>
{

    public CustomerInsightsProjection()
    {
        Identity<IEvent<CustomerCreated>>(x => DateOnly.FromDateTime(x.Timestamp.Date).ToString(CultureInfo.InvariantCulture));
        Identity<IEvent<CustomerDeleted>>(x => DateOnly.FromDateTime(x.Timestamp.Date).ToString(CultureInfo.InvariantCulture));
    }

    public CustomerInsightsResponse Create(IEvent<CustomerCreated> @event)
        => new(@event.Timestamp.Date.ToString(CultureInfo.InvariantCulture), DateOnly.FromDateTime(@event.Timestamp.DateTime), 1);

    public CustomerInsightsResponse Apply(IEvent<CustomerCreated> @event, CustomerInsightsResponse current)
        => current with { NewCustomers = current.NewCustomers + 1 };

    public CustomerInsightsResponse Apply(IEvent<CustomerDeleted> @event, CustomerInsightsResponse current)
        => current with { NewCustomers = current.NewCustomers - 1 };
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Bugs/MultiStream/Bug_2883_ievent_not_working_as_identity_source_in_multistream_projections.cs#L70-L90' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_ievent_for_document_identity_in_projections' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Simple Example of Events Updating Multiple Views

In the following projection, we apply the `MultipleUsersAssignedToGroup` event to multiple
different `UserGroupsAssignment` projected documents with the usage of the `Identities()` method
shown below:

<!-- snippet: sample_view-projection-simple-with-one-to-many -->
<a id='snippet-sample_view-projection-simple-with-one-to-many'></a>
```cs
public partial class UserGroupsAssignmentProjection: MultiStreamProjection<UserGroupsAssignment, Guid>
{
    public UserGroupsAssignmentProjection()
    {
        Identity<UserRegistered>(x => x.UserId);

        // You can now use IEvent<T> as well as declaring this against the core event type
        Identities<IEvent<MultipleUsersAssignedToGroup>>(x => x.Data.UserIds);
    }

    public void Apply(UserRegistered @event, UserGroupsAssignment view)
    {
        view.Id = @event.UserId;
    }

    public void Apply(MultipleUsersAssignedToGroup @event, UserGroupsAssignment view)
    {
        view.Groups.Add(@event.GroupId);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/simple_multi_stream_projection_wih_one_to_many.cs#L14-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-projection-simple-with-one-to-many' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Grouping by DCB Tags <Badge type="tip" text="10.0" /> {#grouping-by-dcb-tags}

If your events are tagged with [DCB tags](/events/dcb), a multi-stream projection can group them by a tag type with
`IdentityFromTag<TTag>()`. Every event carrying a `TTag` tag goes to the document whose identity is the tag's value, no
matter which stream it was appended to:

<!-- snippet: sample_identity_from_tag_projection -->
<a id='snippet-sample_identity_from_tag_projection'></a>
```cs
public class MemberActivity
{
    public Guid Id { get; set; }
    public int BooksBorrowed { get; set; }
    public int BooksOut { get; set; }
    public decimal FinesOwed { get; set; }
}

public class MemberActivityProjection: MultiStreamProjection<MemberActivity, Guid>
{
    public MemberActivityProjection()
    {
        // Every event tagged with a MemberId goes to the member the tag names,
        // whichever stream it was appended to
        IdentityFromTag<MemberId>();
    }

    public void Apply(BookBorrowed e, MemberActivity activity)
    {
        activity.BooksBorrowed++;
        activity.BooksOut++;
    }

    public void Apply(BookReturned e, MemberActivity activity) => activity.BooksOut--;

    public void Apply(FineIssued e, MemberActivity activity) => activity.FinesOwed += e.Amount;

    public void Apply(FinePaid e, MemberActivity activity) => activity.FinesOwed -= e.Amount;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L38-L70' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_identity_from_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The events get their tags from a [tag rule](/events/dcb#tag-rules), so there's no `Identity()` delegate to write for each
event type, and no call site that can forget to tag an event:

<!-- snippet: sample_identity_from_tag_with_a_tag_rule -->
<a id='snippet-sample_identity_from_tag_with_a_tag_rule'></a>
```cs
// One tag table, mt_event_tag_member
opts.Events.RegisterTagType<MemberId>("member");

// Tag every member event with its member when the event is built,
// whatever stream it goes to
opts.Events.TagWith<IMemberEvent>(e => new MemberId(e.Member));
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L85-L94' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_identity_from_tag_with_a_tag_rule' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register the projection like any other. This one runs inline:

<!-- snippet: sample_registering_an_inline_identity_from_tag_projection -->
<a id='snippet-sample_registering_an_inline_identity_from_tag_projection'></a>
```cs
// Updated in the same transaction as the events
opts.Projections.Add<MemberActivityProjection>(ProjectionLifecycle.Inline);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L162-L167' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_an_inline_identity_from_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The tags are stored with the events, and `IdentityFromTag()` makes the async daemon read them back. An async projection,
or a rebuild of this one, groups the events the same way:

<!-- snippet: sample_rebuilding_an_identity_from_tag_projection -->
<a id='snippet-sample_rebuilding_an_identity_from_tag_projection'></a>
```cs
// The daemon reads each event's stored tags back from the tag tables,
// and groups the events again by member
await daemon.RebuildProjectionAsync<MemberActivityProjection>(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L203-L209' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuilding_an_identity_from_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The projection's identity can be the value the tag wraps, like `Guid` here, or the tag type itself if that's a `struct`
Marten can use as a [strong-typed identifier](/documents/identity#strong-typed-identifiers). The whole example, with the
events and the appends, is in [A Projected Document per Tag Value](/events/dcb#projecting-by-tag). Grouping by a tag is
also exact, so the daemon can park, replay or rebuild one document at a time. See
[Grouping Multi-Stream Projections by Tags](/events/projections/grouping-by-tags).

When the tag is the projection's only grouping, [`SingleTagProjection<TDoc, TTag, TId>`](/events/projections/single-tag-projections)
<Badge type="tip" text="10.2" /> declares `IdentityFromTag<TTag>()` for you, and an `[AggregateByTag]` document does
without a projection class at all.

## Grouping that can park a failing identity <Badge type="tip" text="10.0" /> {#grouping-that-can-park-a-failing-identity}

By default in Marten 10, when an async projection throws while applying an event, the daemon
[parks the identity that failed](/events/async-daemon/errors#parking-a-failing-identity) and keeps going for every
other document. To park one identity, the daemon has to be able to find that identity's events again, and how it can
depends on the grouping:

- `IdentityFromStream<TEvent>()` and `IdentityFromTag<TTag>()` are exact: the stream id or the tag finds the events.
  A failing identity is parked, and `RebuildIdentityAsync()` can rebuild one identity on its own.
- `Identity()`, `Identities()` and `CustomGrouping()` are delegates the daemon can't run backwards, so on an apply error the
  projection **pauses**, the same as before Marten 10 for every error. `Identity<IEvent<T>>(e => e.StreamId)` is still a
  delegate, even though it picks the stream id.
- `TenancyGrouping.AcrossTenants` and `RollUpByTenant()` also pause.

A slice index makes the other groupings exact too. `Options.UseSliceIndex()` makes the daemon record which identities
each event went to, at the cost of one more write per batch. It does not help `RollUpByTenant()`, which always pauses, or
a custom grouping combined with a [fan out](/events/projections/fan-out#event-fan-out-rules) that runs before grouping:

```cs
public class InvoiceSummaryProjection: MultiStreamProjection<InvoiceSummary, Guid>
{
    public InvoiceSummaryProjection()
    {
        Identity<InvoiceLineAdded>(x => x.InvoiceId);

        // Lets the daemon park, and replay, one failing InvoiceSummary
        Options.UseSliceIndex();
    }

    // Apply() methods...
}
```

A custom grouping is replayed from the index as it was recorded. Call `RerunCustomGroupingOnReplay()` on the slice
index options to run the grouping again on replay instead. Marten writes a log line at startup for each async
projection saying whether it parks or pauses. See [Rebuilding](/events/projections/rebuilding) for rebuilding one
identity, which needs the same exact grouping, and
[Rebuilding by Identity](/events/projections/rebuilding-by-identity#tags-or-a-slice-index) for choosing between tags and a
slice index. A rebuild of the whole projection by identity needs `UseSliceIndex(SliceIndexRetention.Full)`.

## Rollup by Tenant Id <Badge type="tip" text="7.15.0" />

::: info
This feature was built specifically for a [JasperFx](https://jasperfx.net) client who indeed had this use case in their system
:::

Let's say that your are using conjoined tenancy within your event storage, but want to create some kind of summarized roll up
document per tenant id in a projected document -- like maybe the number of open "accounts" or "issues" or "users."

To do that, there's a recipe for the "event slicing" in multi-stream projections with Marten to just group by the event's
tenant id and make that the identity of the projected document. That usage is shown below:

<!-- snippet: sample_rollup_projection_by_tenant_id -->
<a id='snippet-sample_rollup_projection_by_tenant_id'></a>
```cs
public partial class RollupProjection: MultiStreamProjection<Rollup, string>
{
    public RollupProjection()
    {
        // This opts into doing the event slicing by tenant id
        RollUpByTenant();
    }

    public void Apply(Rollup state, AEvent e) => state.ACount++;
    public void Apply(Rollup state, BEvent e) => state.BCount++;
}

public class Rollup
{
    [Identity]
    public string TenantId { get; set; }
    public int ACount { get; set; }
    public int BCount { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/rolling_up_by_tenant.cs#L92-L114' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rollup_projection_by_tenant_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`RollUpByTenant()` needs no other configuration.

### Grouping across tenants

By default, a multi-stream projection over a conjoined multi-tenanted event store groups each tenant's events
separately, so every tenant gets its own documents (`TenancyGrouping.RespectTenant`). To group events from every tenant
into the same documents instead, set the projection's `TenancyGrouping`:

```cs
public class GlobalProductSalesProjection: MultiStreamProjection<ProductSales, Guid>
{
    public GlobalProductSalesProjection()
    {
        // Events from every tenant are grouped together
        TenancyGrouping = TenancyGrouping.AcrossTenants;

        Identity<ProductSold>(x => x.ProductId);
    }

    // Apply() methods...
}
```
