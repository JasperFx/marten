using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Tags;
using Marten.Events.Archiving;
using Marten.Storage;
using Marten.Storage.Metadata;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Schema;

internal class EventTagTable: Table
{
    private readonly bool _archivedPartitioning;

    /// <summary>
    /// #6489: the tag type's table as SQL must name it, schema-qualified. The schema object quotes its name, so a
    /// suffix with an upper-case letter creates <c>"mt_event_tag_Course"</c>; written bare, PostgreSQL folds the name
    /// to lower case and finds no such relation. A lower-case suffix renders bare, exactly as before.
    /// </summary>
    internal static string QualifiedNameFor(string schemaName, ITagTypeRegistration registration)
        => QualifiedNameFor(schemaName, registration.TableSuffix);

    /// <inheritdoc cref="QualifiedNameFor(string, ITagTypeRegistration)" />
    internal static string QualifiedNameFor(string schemaName, string tableSuffix)
        => $"{schemaName}.{SchemaUtils.QuoteName($"mt_event_tag_{tableSuffix}", SchemaUtils.IdentifierUsage.General)}";

    public EventTagTable(EventGraph events, ITagTypeRegistration registration)
        : base(new PostgresqlObjectName(events.DatabaseSchemaName, $"mt_event_tag_{registration.TableSuffix}"))
    {
        _archivedPartitioning = events.UseArchivedStreamPartitioning;
        var pgType = PostgresqlTypeFor(registration.SimpleType);
        var isConjoined = events.TenancyStyle == TenancyStyle.Conjoined;

        // Composite primary key with value first for query performance
        AddColumn("value", pgType).NotNull().AsPrimaryKey();

        // Add tenant_id to PK for conjoined tenancy to enable tenant-scoped tag queries
        if (isConjoined)
        {
            AddColumn<TenantIdColumn>().AsPrimaryKey();
        }

        if (events.UseArchivedStreamPartitioning)
        {
            // When mt_events is partitioned by is_archived, its PK includes is_archived.
            // The FK must reference all PK columns, so we need is_archived in this table too.
            AddColumn("seq_id", "bigint").NotNull().AsPrimaryKey();

            var archiving = AddColumn<IsArchivedColumn>();
            archiving.AsPrimaryKey();
            archiving.PartitionByListValues().AddPartition("archived", true);

            ForeignKeys.Add(new ForeignKey(
                PostgresqlIdentifier.Shorten($"fkey_mt_event_tag_{registration.TableSuffix}_seq_id_is_archived"))
            {
                ColumnNames = new[] { "seq_id", "is_archived" },
                LinkedNames = new[] { "seq_id", "is_archived" },
                LinkedTable = new PostgresqlObjectName(events.DatabaseSchemaName, "mt_events")
            });
        }
        else
        {
            AddColumn("seq_id", "bigint").NotNull().AsPrimaryKey()
                .ForeignKeyTo(new PostgresqlObjectName(events.DatabaseSchemaName, "mt_events"), "seq_id");
        }

        PrimaryKeyName = PostgresqlIdentifier.Shorten($"pk_mt_event_tag_{registration.TableSuffix}");

        // The primary key leads with value, which answers "which events carry this tag" but not "which tag
        // rows belong to this event". PostgreSQL asks the second question of every tag table for each
        // mt_events row any path deletes (the foreign key's check), and so does every delete of an event's
        // tag rows ahead of the event. Without an index leading with seq_id, each of those is a scan of the
        // whole tag table.
        Indexes.Add(new IndexDefinition(PostgresqlIdentifier.Shorten($"idx_mt_event_tag_{registration.TableSuffix}_seq_id"))
        {
            Columns = ["seq_id"]
        });
    }

    public override async Task<ISchemaObjectDelta> CreateDeltaAsync(DbDataReader reader, CancellationToken ct = default)
    {
        var delta = await base.CreateDeltaAsync(reader, ct).ConfigureAwait(false);

        // #6081: a tag table from before archived stream partitioning needs its rows' is_archived from mt_events
        if (_archivedPartitioning && delta is TableDelta tableDelta && EventTagTableArchivingUpgrade.Applies(tableDelta.Actual))
        {
            return new EventTagTableArchivingUpgrade(this, tableDelta.Actual!, Identifier.Schema);
        }

        return delta;
    }

    internal static string PostgresqlTypeFor(Type simpleType)
    {
        if (simpleType == typeof(string)) return "text";
        if (simpleType == typeof(Guid)) return "uuid";
        if (simpleType == typeof(int)) return "integer";
        if (simpleType == typeof(long)) return "bigint";
        if (simpleType == typeof(short)) return "smallint";
        if (simpleType == typeof(DateOnly)) return "date";

        throw new ArgumentOutOfRangeException(nameof(simpleType),
            $"Unsupported tag value type '{simpleType.Name}'. Supported types: {string.Join(", ", TagValueCodec.SupportedValueTypes.Select(x => x.Name))}.");
    }

    /// <summary>
    ///     #6341: the SQL text of a tag table's value column, the same text <see cref="TagValueCodec.Format" /> writes.
    ///     A plain <c>::text</c> cast of a <c>date</c> follows the session's DateStyle, so a date is rendered with
    ///     <c>to_char</c> as <c>YYYY-MM-DD</c> instead. <c>to_char</c> is null for the infinities a rich append stored for
    ///     the first and the last day before #6488, so those are written as the days they stand for.
    /// </summary>
    internal static string ValueAsText(string column, Type simpleType)
    {
        return simpleType == typeof(DateOnly)
            ? $"coalesce(to_char({column}, 'YYYY-MM-DD'), case when {column} = 'infinity'::date then '9999-12-31' when {column} = '-infinity'::date then '0001-01-01' end)"
            : $"{column}::text";
    }
}
