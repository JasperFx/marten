# Indexing Documents

::: warning
In all recent versions, Marten owns all the indexes on Marten controlled tables, so any custom indexes needs to be done
through Marten itself, or you need to bypass Marten's own facilities for schema management to avoid having Marten drop
your custom indexes.
:::

Marten gives you a couple options for speeding up queries --
which all come at the cost of slower inserts because it's an imperfect world. Marten supports the ability to configure:

* Indexes on the JSONB data field itself
* Duplicate properties into separate database fields with a matching index for optimized querying
* Choose how Postgresql will search within JSONB documents
* DDL generation rules
* How documents will be deleted

My own personal bias is to avoid adding persistence concerns directly to the document types, but other developers
will prefer to use either attributes or the new embedded configuration option with the thinking that it's
better to keep the persistence configuration on the document type itself for easier traceability. Either way,
Marten has you covered with the various configuration options shown here.

For advice on picking an indexing strategy, see [Indexing JSON Documents in Marten and Polecat](https://jasperfx.net/news/indexing-json-documents-marten-polecat). The index definitions themselves are applied by Weasel, whose [PostgreSQL table and index support](https://weasel.jasperfx.net/postgresql/tables.html) is documented separately.

## Which Indexes Are Used <Badge type="tip" text="10.0" /> {#which-indexes-are-used}

Every index costs every write, and indexes declared over the life of an application pile up. `DocumentStore`
implements JasperFx's `IDocumentStoreDiagnostics.DescribeIndexUsageAsync()`, which reports each index on a document
type's table with what it earns and what it costs ([#6208](https://github.com/JasperFx/marten/issues/6208)):

```cs
var diagnostics = (IDocumentStoreDiagnostics)store;
var usage = await diagnostics.DescribeIndexUsageAsync("User");

foreach (var index in usage!.Indexes)
{
    // index.Name, index.Definition, index.IsUnique, index.IsPrimaryKey,
    // index.SizeBytes, index.Scans, index.LastUsed, index.WritesSinceWindowStart
}

// usage.WindowStart: when PostgreSQL's counters started (pg_stat_database.stats_reset)
```

The numbers come from PostgreSQL's cumulative statistics: `pg_stat_all_indexes` for scans (and `last_idx_scan` on
PostgreSQL 16 and later), `pg_index` for the definition and flags, and `pg_relation_size` for the size. Keep in mind:

* The counters are per server, so a read replica keeps its own, and they run from `WindowStart`. If the statistics have
  never been reset, `WindowStart` is null and the counters run from the database's creation.
* PostgreSQL doesn't count index writes. `WritesSinceWindowStart` is the table's inserts and non-HOT updates, which add
  an entry to every index; a partial index is maintained only for the rows it covers.
* Each connection flushes its statistics at most once a second, so the latest reads may not be counted yet.
* An index of a partitioned table, conjoined tenancy partitioned by tenant for example, is reported once by the parent
  table's index name, with its partitions' scans and sizes summed.
* Under database-per-tenant, the report is of the default database. An unknown document type returns null.

Treat the report as advice. An index you declared in Marten's configuration comes back on the next migration if you drop
it by hand, so remove it from the configuration instead.
