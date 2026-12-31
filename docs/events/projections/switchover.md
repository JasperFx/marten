# Projection Switchover <Badge type="tip" text="10.8" /> {#projection-switchover}

When the code of an async projection changes, the documents it stored before are still what the old code made of the
events. A [rebuild](/events/projections/rebuilding) repairs that, but it empties the table first, and until it is done
your users find half of the documents.

With the switchover, Marten builds a second set of the projection's tables beside the live ones, from all events and with
the code that is deployed now. The live tables stay as they are and go on being updated. When the copy has caught up, the
two sets change places in one short transaction. The old tables are kept, so that you can go back.

It works like this:

1. **Building.** The copy's tables are created in a schema of their own, and the async daemon fills them. This takes as
   long as a rebuild.
2. **Following.** The copy has caught up and stays a little behind the live tables. It can stay like this for days, while
   you compare the two. Every event is processed twice until you switch or give up.

   The copy only catches up while the async daemon has time to spare. When the live tables themselves fall behind the events
   that are appended, the copy stays behind too, and it is ready when there is less traffic.

3. **The switch.** The live shards of the projection pause, the copy catches up to exactly the same event, and the tables
   change places. Then the live shards go on, now with the new tables. Your application goes on reading and writing. For a
   few milliseconds its statements on these tables wait.
4. **Afterwards.** The old tables are in the retired schema until you drop them or go back.

By default the switch waits for a person. Nothing is switched because a build has finished.

## Turning it on {#turning-the-switchover-on}

```cs
opts.Projections.EnableSwitchover = true;
```

This adds three tables to the schema of the event store, `mt_projection_generations`, `mt_projection_copies` and
`mt_projection_copy_shards`, and a trigger on `mt_event_progression`. The trigger refuses the progress of a node that
missed a switch. Otherwise that node would go on as if nothing had happened and skip documents in the new tables.

::: warning
Deploy this to every node before you build a copy. A node that runs an older version of Marten doesn't pause for a switch.
It can't damage anything, because its writes are refused, but the switch is refused as well until it is gone.
:::

Leave the setting on after the first switch. To turn it off, or to deploy an older version of Marten again, follow
[the steps below](#going-back-to-an-older-marten).

## Running a switchover {#running-a-switchover}

From the command line of your application:

```bash
# Create the new tables and begin to fill them
dotnet run -- projections switchover Trip --start

# How far is it, and what stands in the way of a switch?
dotnet run -- projections switchover Trip --status

# Pause, catch up and switch
dotnet run -- projections switchover Trip --switch

# The old tables catch up and take over again
dotnet run -- projections switchover Trip --back

# Give up before the switch, or drop the old tables after it
dotnet run -- projections switchover Trip --abandon
dotnet run -- projections switchover Trip --drop-old
```

`--abandon` and `--drop-old` ask for a confirmation, which `--yes` skips in a script. `--json status.json` writes the status or
the results to a file.

Or from code:

```cs
var switchovers = store.ProjectionSwitchovers();

await switchovers.StartAsync("Trip");
var status = await switchovers.ReadStatusAsync("Trip");
var results = await switchovers.SwitchAsync("Trip");
```

Each of these does it for every database of the store, or for the one you name, and tells you the outcome for each. When a
switch is refused the result has every reason, not only the first, and nothing has changed.

If you would rather not wait for a person, add `--when-ready`, or change your mind later with `--hold`. In code that is
`SwitchMode` in the options of `StartAsync()`. Even then the switch waits when there is something that a person should
look at, such as documents that the switch would bring back.

Every node has to have the projection's definition that the switchover was started with. When you edited the projection in
the meantime and know that it still makes the same documents, `--accept` takes the definition in this build instead. After
any other change give up with `--abandon` and start again.

## Which projections it works for {#which-projections-can-be-switched-over}

- Async single stream projections and multi stream projections that store one document type in Marten's own tables.
- [Composite projections](/events/projections/composite) of such projections. The whole composite is built and switched
  together, because its members read each other's documents.
- Every tenancy: single tenant, conjoined, partitioned by tenant, tenant partitioned events and a database per tenant.
- Projections that run in several [shards](/events/projections/shards).

Everything else is refused before anything is created: inline and live projections, event projections, flat table and EF
Core projections, and your own storage. Two kinds of composites aren't supported yet and are refused as well:

- **A composite with `KeepUnchangedMembers`.** A switchover builds every member. If that's all right, turn the option off for
  this deployment, switch over, and turn it on again afterwards. To switch back later, turn it off again first. The option
  isn't part of the projection's definition, so changing it alone never counts as a changed projection. In a composite with
  more than one stage the option has no effect, so nothing is refused there.
- **A composite inside a composite.** Rebuild the outer one the normal way. Or add the inner projections directly to the outer
  composite, which takes one normal rebuild. Later changes can then be switched over.

::: tip
A projection should read with the session it is given. While the copy is built, that session reads the copy's documents of
this projection, or of the other members of its composite. A document store that the projection got through its constructor
reads the live tables, which are at a different event, and the copy would be wrong without anybody noticing. So such a
projection is refused. If it only reads documents that have nothing to do with the projection, allow it:

```cs
opts.Projections.Switchover.AllowOwnSessions<TripProjection>();
```

Marten looks at the types of constructor parameters and fields. It can't see what a factory or one of your own services
hides.
:::

## The schemas {#the-schemas-of-a-copy}

The copy is built in the schema of the live tables with `_shadow` at the end, and the tables that a switch takes out go to
the one with `_retired`. For documents in `public` that is `public_shadow` and `public_retired`. Marten creates both if its
user may do so. Otherwise create them, and make that user their owner.

## What changes for your application {#what-changes-with-a-switch}

- **What the application did to these documents itself is lost.** The copy has only what the projection makes of the events.
  A document that your own code changed is as the events make it, and one that it deleted **comes back**. Marten compares the
  ids on both sides before a switch and tells you how many documents only one side has. `--compare` does it at once.
- `mt_last_modified` and `mt_version` are those of the build. A query with `ModifiedSince()` finds every document after a
  switch.
- **Personal data stays in the old tables until you drop them.** A single document or event that you delete or mask is not
  touched in the retired tables. Removing a whole tenant is different: `DeleteAllTenantDataAsync()` and
  `RemoveMartenManagedTenantsAsync()` remove the tenant from the live tables, from a copy that is being built or waits for
  its switch, and from the old tables after a switch. SQL of your own that deletes a tenant has to cover the shadow and the
  retired schema as well.
- After [compacting a stream](/events/compacting) the old tables can't be brought up to date for that stream any more.
  Marten refuses to compact a stream that a copy still has to read, but the old tables only read again when you go back.
- `DeleteAllDocumentsAsync()`, `DeleteAllEventDataAsync()` and `CompletelyRemoveAllAsync()` drop every copy and every old
  table as well.

## Building the copy by identity {#building-a-copy-by-identity}

When a projection is [rebuilt by identity](/events/projections/rebuilding-by-identity), its copy is built that way too: one
document at a time with all of its events, up to where the live projection was when the copy began. After that the copy
follows event by event like any other. A crash or a deployment in the middle doesn't start it over.

`projections switchover --status` shows how many identities are done. The position of the copy stays at 0 until the last one
is, so it says nothing about the progress here.

A copy can't [park an identity](/events/async-daemon/errors#parking-a-failing-identity). One that fails stops the copy until
it can be built. Where a rebuild falls back to the sequence, for example in a composite or with a shard count, the copy does
so as well.

## Read replicas {#switchover-and-read-replicas}

The switch arrives on a replica as one transaction, so a query there finds the old tables or the new ones and never
something in between. Two things are different from the primary:

- Marten can't see the transactions of a replica. One that began before the copy was finished and runs at repeatable read or
  serializable can find the new table **empty**, without an error. On the primary the switch waits for those.
- A long query on the replica holds the switch up there, and everybody who reads the tables on that replica waits behind it,
  for up to `max_standby_streaming_delay`.

A switch reports the replicas that are connected and goes on. Pause long reports on a replica while you switch.

## Many tenants {#switchover-with-many-tenants}

The switch only moves the tables. Their partitions stay attached to them and are moved to the right schema directly after
it, two at a time. Reads and writes go through the table, so your application doesn't notice, and the time of a switch
doesn't grow with the number of tenants.

A foreign key is the exception. When a table outside of the projection refers to one of its tables, PostgreSQL locks every
partition of that table while the key is moved to the new one, in the same transaction. The switch then needs a lock or more
for each tenant.

Until the partitions have followed, SQL of your own that names a partition instead of its table reads the old data. Adding
or removing a tenant finishes the move first, and tells you to try again when a long transaction is in the way. If a node
stops in the middle, another one goes on.

## When a switch is refused {#when-a-switch-is-refused}

The live tables are as they were, and the projection goes on with them. `projections switchover --status` shows what is
known before you try.

| Code | What it means, and what to do |
| --- | --- |
| `unknown-projection`, `unsupported-projection` | See [which projections it works for](#which-projections-can-be-switched-over) |
| `own-sessions` | The projection is given a document store or a session of its own. See above |
| `shared-document` | Another projection writes the same document type, and its documents would be lost |
| `not-same-position` | A live shard moved after the pause, or a member of a composite isn't where the composite is. Usually a node that didn't pause. Finish the deployment and switch again |
| `parked-identities` | Events are [parked](/events/async-daemon/errors#parking-a-failing-identity). The copy already has them, so a replay after the switch would apply them twice. Replay or discard them first |
| `old-snapshot` | A transaction is still open that began before the copy was finished. The message names the session. End it, or wait. A connection that ran a query in a transaction and does nothing since then counts, whatever its isolation level, as soon as anything was written on the server after it began. On a busy server that is almost at once, so the switch waits for such transactions to end, up to `OlderTransactionTimeout` |
| `lock-timeout` | Somebody kept using the tables. The message names the session. Marten never ends it for you |
| `trigger`, `rule`, `view`, `parsed-function`, `policy`, `dependent-object` | These belong to the old table itself and would keep reading it, or be missing on the new one. Drop them, switch, and create them again |
| `publication` | Logical replication follows the old table. See [tables in a publication](#tables-in-a-publication) |
| `foreign-key-of-partitioned-table` | Before PostgreSQL 18 a foreign key from a partitioned table can't be added again without checking every row under a lock. Drop it and create it again after the switch |
| `foreign-key-changed` | A foreign key was added or removed at that moment. Switch again |
| `foreign-key-between-copies` | Someone added a foreign key between the live tables and the copy. Give up with `--abandon` and start again |
| `columns-differ`, `row-security-differs`, `partitions-differ`, `tables-differ`, `copy-table-missing` | Live and copy don't have the same structure, usually because of a deployment after the copy was made. Give up with `--abandon` and start again |
| `live-table-missing` | Apply the schema changes first |
| `shadow-schema-in-use`, `retired-schema-in-use`, `name-in-use` | Tables are where the copy or the old tables would go. After an earlier switch, drop the retired tables first |
| `partitions-to-follow` | An earlier switch is still moving partitions. Try again |
| `lock-table-too-small` | PostgreSQL has room for `max_locks_per_transaction` × (`max_connections` + `max_prepared_transactions`) locks, and a switch leaves half of it free |
| `not-owner`, `schema-not-usable` | Only the owner of a table can move it, and it needs the right to create something in the other schema |
| `guard-missing` | The trigger on `mt_event_progression` is missing or disabled. Apply the schema changes again |

Permissions that you granted on the live tables are copied to the new ones in the same transaction.

### Tables in a publication {#tables-in-a-publication}

A publication for logical replication follows the old table, so after a switch its subscribers wouldn't get the documents of
the new one. Marten refuses to build a copy, and refuses the switch, while a table of the projection is in a publication. That
is a publication that lists the table, one for its schema (`FOR TABLES IN SCHEMA`), or one `FOR ALL TABLES`. There's no
setting to go on anyway. Do this instead:

1. Take the tables of the projection out of the publication, before you start the switchover. A publication
   `FOR ALL TABLES` or for the schema can't leave out a table, so replace it with one that lists its tables.
2. Start the switchover and switch.
3. Put the tables back into the publication.
4. Set the subscription up again for these tables with a fresh copy of the data. The rows that the subscriber has are from the
   old tables.

Between the first step and the last, the subscriber doesn't get changes to these tables. If you may want to
[switch back](#going-back-to-the-old-tables), do steps 3 and 4 after that, because switching back is refused for the same reason.

The reasons that come from the async daemon, such as a shard that doesn't report or a copy that is too far behind, are in
the same list with a text that says what to do.

## Settings {#switchover-settings}

`opts.Projections.Switchover` has the limits of the switch itself. All of them are upper limits. The time for the whole
switch is `SwitchTimeout` in `SwitchoverOptions`, 60 seconds by default, and Marten divides it: half for older
transactions, up to three quarters for the locks, and the rest for moving the tables. So a shorter `SwitchTimeout` shortens
the others too, and no combination of them is wrong.

| Setting | Default | What it does |
| --- | --- | --- |
| `OlderTransactionTimeout` | 30 seconds | How long the switch waits for transactions that began before the copy was finished. Raise it, together with `SwitchTimeout`, when reports regularly run longer. The projection is paused meanwhile |
| `LockTimeout` | 200 milliseconds | How long one attempt waits for the lock on the tables. Your users wait just as long behind it. Keep it below PostgreSQL's `deadlock_timeout`, 1 second by default, so that the switch gives way and not your application |
| `LockAttempts` | 20 | How often it tries. Raise it when tables are busy with short transactions |
| `LockRetryDelay` | 500 milliseconds | How long your users have the tables to themselves between two attempts |
| `AllowOwnSessions<T>()` | none | Allows a copy of a projection that is given a document store. See [which projections it works for](#which-projections-can-be-switched-over) |

## Going back {#going-back-to-the-old-tables}

`projections switchover Trip --back` lets the old tables catch up with the code that is deployed now, and switches them
in. It works until you drop them. Documents that no event has touched since the first switch are then as they were
before it. Side effects are not raised a second time, in either direction.

If the code that is deployed now can't read the old documents, they can't catch up. The status says so, and the live tables
go on.

## Going back to an older version of Marten {#going-back-to-an-older-marten}

A node with a version of Marten before 10.8, or with the setting turned off, doesn't know of a switch. After the first one the
database refuses its progress for the projection, and a rebuild from it changes nothing. So a rollback would
make the projection stand still, also when you went back to the old tables or dropped them. Remove this protection first:

1. Give up every copy with `--abandon`, and drop the old tables of every projection with `--drop-old`.
2. Remove the protection, while the setting is still on:

   ```bash
   dotnet run -- projections switchover --remove-protection
   ```

3. Deploy the older version, or this one without the setting. The projections go on all the time.

`--remove-protection` works on the whole database, and is refused as long as a projection has a copy or old tables.
`--status` says whether the protection is on. The next switch turns it on again for its projection.

Remove it only right before you go back. Until the next switch, a node that slept through an earlier one is no longer
stopped.

::: warning
When you're on Marten 10.8 again, stop every older node before the next switch. An older node that holds the lock of a shard is
noticed, and the switch is refused. One whose daemon runs with `DaemonMode.Solo` takes no lock, so nothing can notice it
before the switch.
:::

When the older version is running already and the projection stands still, one statement has the same effect. With the
schema of your event store:

```sql
update your_schema.mt_projection_generations set guarded = false;
```

It doesn't check for copies and old tables. Look for them in the schemas that end with `_shadow` and `_retired`.

## Finish the deployment first {#finish-the-deployment-before-a-switch}

The copy is built by the code of one version of your application, and every node that takes part has to run it. A node with
an older version of the application, on Marten 10.8 and with the setting, is not refused when it starts after a switch. It
writes into the new tables with the old code, as in any deployment. So switch when no older node is left.
