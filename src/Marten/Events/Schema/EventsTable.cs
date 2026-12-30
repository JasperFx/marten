using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Marten.Events.Archiving;
using Marten.Storage;
using Marten.Storage.Metadata;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using Weasel.Postgresql.Tables.Partitioning;

namespace Marten.Events.Schema;

#region sample_EventsTable

internal class EventsTable: Table
{
    public EventsTable(EventGraph events): this(events, false)
    {
    }

    public override async Task<ISchemaObjectDelta> CreateDeltaAsync(DbDataReader reader, CancellationToken ct = default)
    {
        var delta = await base.CreateDeltaAsync(reader, ct).ConfigureAwait(false);

        // An index without the option is changed in place by HStoreTagIndexFastUpdate, never rebuilt
        return delta is TableDelta { Actual: { } actual } && HStoreTagIndexFastUpdate.Reconcile(this, actual)
            ? new TableDelta(this, actual)
            : delta;
    }

    /// <summary>
    ///     #5765: <paramref name="forSchema" /> builds the table as the database must be shaped, which
    ///     always includes the cheap, nullable columns (the metadata columns and <c>is_skipped</c>) even when
    ///     their flag is off. Two stores or apps on one schema that differ only in those flags would otherwise
    ///     drop each other's columns (#5309). Every other caller wants the ACTIVE shape, the one the
    ///     append/select code reads and writes, so the flags keep governing behavior.
    /// </summary>
    internal EventsTable(EventGraph events, bool forSchema): base(new PostgresqlObjectName(events.DatabaseSchemaName, "mt_events"))
    {
        foreach (var index in events.IgnoredIndexes)
            IgnoredIndexes.Add(index);

        AddColumn(new SequenceColumn()).AsPrimaryKey();
        AddColumn(new EventTableColumn("id", x => x.Id)).NotNull();
        AddColumn(new StreamIdColumn(events));

        AddColumn(new VersionColumn());
        AddColumn<EventJsonDataColumn>();
        // #4515: nullable sibling to `data` for binary event payloads. NULL
        // for JSON-serialized events; bytes (e.g. MemoryPack) for events
        // opted in via [BinaryEvent] / opts.Events.UseBinarySerializer<T>(...).
        AddColumn<EventBdataColumn>();
        AddColumn<EventTypeColumn>();
        AddColumn(new EventTableColumn("timestamp", x => x.Timestamp))
            .NotNull().DefaultValueByString("(now())");

        // #4596 Session 1: PostgreSQL requires the partition column in every
        // unique constraint on a partitioned table, PK included. When
        // UseTenantPartitionedEvents is on, mark tenant_id as part of the PK
        // alongside seq_id.
        //
        // #5234: tenant_id here is NOT merely about satisfying the PG rule, which is what this
        // comment used to claim. Under UseTenantPartitionedEvents every tenant draws from its own
        // mt_events_sequence_{suffix} (QuickAppendEventFunction), so seq_id is genuinely
        // NON-unique across tenants — seq_id = 1 exists in every tenant's partition, and the
        // composite (seq_id, tenant_id) is what actually identifies an event. Any query or
        // rewrite of mt_events that keys on seq_id alone is a cross-tenant operation in this
        // mode; that stale claim is the likely reason three of them shipped without a tenant
        // predicate. See ConjoinedEventFilter.
        var tenantIdColumn = AddColumn<TenantIdColumn>();
        if (events.UseTenantPartitionedEvents)
        {
            tenantIdColumn.AsPrimaryKey();
        }

        AddColumn<DotNetTypeColumn>().AllowNulls();

        AddIfActive(events.Metadata.CorrelationId, forSchema);
        AddIfActive(events.Metadata.CausationId, forSchema);
        AddIfActive(events.Metadata.Headers, forSchema);
        AddIfActive(events.Metadata.UserName, forSchema);

        if (forSchema || events.EnableEventSkippingInProjectionsOrSubscriptions)
        {
            AddColumn<bool>("is_skipped").DefaultValueByExpression("FALSE");
        }

        // DCB HStore mode: tag key-value pairs live inline on the event row, and a
        // single GIN index covers all tag types via the @> containment operator.
        if (events.DcbStorageMode == DcbStorageMode.HStore)
        {
            AddColumn("tags", "hstore").AllowNulls();
            var tagIndex = new IndexDefinition(EventGraph.HStoreTagIndexName)
            {
                Method = IndexMethod.gin,
                Columns = ["tags"],

                // #5268: a plain CREATE INDEX holds ACCESS EXCLUSIVE on mt_events for the whole GIN
                // build, so turning HStore mode on for an existing store costs a write outage. Opting
                // in hands the shape to Weasel, which emits CONCURRENTLY as a command of its own on an
                // ordinary table and the ON ONLY parent / concurrent child / ATTACH PARTITION sequence
                // on a partitioned one (weasel#502 + #522) -- PostgreSQL refuses CONCURRENTLY on a
                // partitioned parent outright. Needs Weasel >= 9.27.0 for the partitioned case.
                IsConcurrent = events.BuildHStoreTagIndexConcurrently
            };

            HStoreTagIndexFastUpdate.TurnOff(tagIndex);
            Indexes.Add(tagIndex);
        }

        if (events.TenancyStyle == TenancyStyle.Conjoined)
        {
            // #4606: under UseTenantPartitionedEvents, mt_events is itself a partitioned
            // table (by tenant_id) and so is mt_streams. Declaring a parent-level FK from
            // mt_events → mt_streams makes Postgres auto-propagate a partition-targeting
            // FK (mt_events → mt_streams_<tenant>) into mt_events as an INHERITED constraint
            // the moment the first mt_streams_<tenant> partition is attached. The next
            // mt_events_<tenant> partition-attach then trips
            // `42P16: cannot drop inherited constraint` because Weasel's
            // additivelyMigrateTablesForNewPartitions treats the auto-propagated FK as an
            // "extra" (not in Marten's declared FK set) and tries to drop it, which
            // Postgres refuses on an inherited constraint. The downstream symptom is
            // 23514 on the first event append because the partition attach was silently
            // swallowed by the migration's catch block.
            //
            // Skipping the explicit FK trades database-level referential integrity from
            // mt_events to mt_streams for the per-tenant-partitioning combination
            // working at all. Marten's append path always inserts/updates the stream row
            // before persisting events, so application-level integrity is preserved;
            // external tooling that writes mt_events directly without ensuring the
            // stream exists in mt_streams is the only at-risk path, and that's already
            // outside Marten's contract. The non-partitioned and archived-partitioning
            // shapes keep their FK because they don't trigger the auto-propagation.
            var skipMtEventsFkForTenantPartitioning = events.UseTenantPartitionedEvents;

            if (events.UseArchivedStreamPartitioning)
            {
                if (!skipMtEventsFkForTenantPartitioning)
                {
                    ForeignKeys.Add(new ForeignKey("fkey_mt_events_stream_id_tenant_id_is_archived")
                    {
                        ColumnNames = new[] { TenantIdColumn.Name, "stream_id", "is_archived" },
                        LinkedNames = new[] { TenantIdColumn.Name, "id", "is_archived" },
                        LinkedTable = new PostgresqlObjectName(events.DatabaseSchemaName, "mt_streams")
                    });
                }

                Indexes.Add(new IndexDefinition("pk_mt_events_stream_and_version")
                {
                    IsUnique = true, Columns = new[] { TenantIdColumn.Name, "stream_id", "version", "is_archived" }
                });
            }
            else
            {
                if (!skipMtEventsFkForTenantPartitioning)
                {
                    ForeignKeys.Add(new ForeignKey("fkey_mt_events_stream_id_tenant_id")
                    {
                        ColumnNames = new[] { TenantIdColumn.Name, "stream_id" },
                        LinkedNames = new[] { TenantIdColumn.Name, "id" },
                        LinkedTable = new PostgresqlObjectName(events.DatabaseSchemaName, "mt_streams")
                    });
                }

                Indexes.Add(new IndexDefinition("pk_mt_events_stream_and_version")
                {
                    IsUnique = true, Columns = new[] { TenantIdColumn.Name, "stream_id", "version" }
                });
            }


        }
        else
        {
            if (events.UseArchivedStreamPartitioning)
            {
                ForeignKeys.Add(new ForeignKey("fkey_mt_events_stream_id_is_archived")
                {
                    ColumnNames = new[] { "stream_id", "is_archived" },
                    LinkedNames = new[] { "id", "is_archived" },
                    LinkedTable = new PostgresqlObjectName(events.DatabaseSchemaName, "mt_streams"),
                    DeleteAction = Weasel.Core.CascadeAction.Cascade
                });

                Indexes.Add(new IndexDefinition("pk_mt_events_stream_and_version")
                {
                    IsUnique = true, Columns = new[] { "stream_id", "version", "is_archived" }
                });
            }
            else
            {
                ForeignKeys.Add(new ForeignKey("fkey_mt_events_stream_id")
                {
                    ColumnNames = new[] { "stream_id" },
                    LinkedNames = new[] { "id" },
                    LinkedTable = new PostgresqlObjectName(events.DatabaseSchemaName, "mt_streams"),
                    DeleteAction = Weasel.Core.CascadeAction.Cascade
                });

                Indexes.Add(new IndexDefinition("pk_mt_events_stream_and_version")
                {
                    IsUnique = true, Columns = new[] { "stream_id", "version" }
                });
            }
        }

        if (events.EnableUniqueIndexOnEventId)
        {
            Indexes.Add(new IndexDefinition("idx_mt_events_event_id")
            {
                IsUnique = true, Columns = ["id"]
            });
        }

        if (events.EnableEventTypeIndex)
        {
            Indexes.Add(new IndexDefinition("idx_mt_events_event_type_seq_id")
            {
                Columns = ["type", "seq_id"]
            });
        }

        var archiving = AddColumn<IsArchivedColumn>();
        if (events.UseArchivedStreamPartitioning)
        {
            archiving.PartitionByListValues().AddPartition("archived", true);
        }

        // #4596 Session 1: per-tenant partitioning of mt_events via the existing
        // ManagedListPartitions instance. The combination with archived-partitioning
        // is rejected at config time (StoreOptions.Validate) — sub-partitioning is a
        // future deliverable. Partition rows arrive on the fly as tenants join, via
        // the standard `additivelyMigrateTablesForNewPartitions` path that scans every
        // table whose Partitioning uses this manager.
        if (events.UseTenantPartitionedEvents)
        {
            // Auto-init in StoreOptions.Validate guarantees TenantPartitions is non-null
            // by the time the EventsTable is constructed for schema generation.
            var manager = events.Options.TenantPartitions!.Partitions;
            Partitioning = new ListPartitioning { Columns = [TenantIdColumn.Name] }
                .UsePartitionManager(manager);

            // #4753 (mirrors #4706 for DocumentTable): a Marten-managed LIST partitioning keeps its
            // PARTITION BY clause but is exempt from child-partition reconciliation in the generic
            // schema diff. The per-tenant partitions are created out-of-band by
            // AddMartenManagedTenantsAsync / AddTenantToShardAsync (the additive path). Without this,
            // re-applying an unchanged schema over existing data sees the live per-tenant partitions
            // as "unexpected" and destructively rebuilds mt_events (CREATE _temp / DROP CASCADE /
            // recreate parent / INSERT…SELECT), failing with 23514 because the rebuilt parent has no
            // partitions yet. Setting this makes Weasel's destructive Rebuild path unreachable.
            IgnorePartitionsInMigration = true;
        }
    }

    internal IList<IEventTableColumn> SelectColumns()
    {
        var columns = new List<IEventTableColumn>();
        columns.AddRange(Columns.OfType<IEventTableColumn>());

        var data = columns.OfType<EventJsonDataColumn>().Single();
        var typeName = columns.OfType<EventTypeColumn>().Single();
        var dotNetTypeName = columns.OfType<DotNetTypeColumn>().Single();
        // #4515: bdata (nullable bytea) for binary event payloads. Pinned at
        // position 3 in the SELECT projection so EventDocumentStorage.Resolve
        // can pick JSON-vs-binary deserialization from a stable ordinal
        // before the per-column metadata loop runs.
        var bdata = columns.OfType<EventBdataColumn>().Single();

        columns.Remove(data);
        columns.Insert(0, data);
        columns.Remove(typeName);
        columns.Insert(1, typeName);
        columns.Remove(dotNetTypeName);
        columns.Insert(2, dotNetTypeName);
        columns.Remove(bdata);
        columns.Insert(3, bdata);

        return columns;
    }

    private void AddIfActive(MetadataColumn column, bool forSchema)
    {
        if (forSchema || column.Enabled)
        {
            AddColumn(column);
        }
    }
}

#endregion
