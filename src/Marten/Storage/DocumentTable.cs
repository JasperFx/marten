using System;
using System.Collections;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using Marten.Internal.CodeGeneration;
using Marten.Schema;
using Marten.Storage.Metadata;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Storage;

internal class DocumentTable: Table
{
    private readonly DocumentMapping _mapping;

    public DocumentTable(DocumentMapping mapping) : base(mapping.TableName)
    {
        // validate to ensure document has an Identity field or property
        mapping.CompileAndValidate();

        _mapping = mapping;

        foreach (var index in mapping.IgnoredIndexes)
            IgnoredIndexes.Add(index);

        var idColumn = new IdColumn(mapping);

        // Per https://github.com/JasperFx/marten/issues/2430 the tenant_id needs to be first in
        // PK
        if (mapping.TenancyStyle == TenancyStyle.Conjoined && mapping.PrimaryKeyTenancyOrdering == PrimaryKeyTenancyOrdering.TenantId_Then_Id)
        {
            AddColumn(mapping.Metadata.TenantId).AsPrimaryKey();
        }

        AddColumn(idColumn).AsPrimaryKey();

        if (mapping.TenancyStyle == TenancyStyle.Conjoined && mapping.PrimaryKeyTenancyOrdering == PrimaryKeyTenancyOrdering.Id_Then_TenantId)
        {
            AddColumn(mapping.Metadata.TenantId).AsPrimaryKey();

            Indexes.Add(new DocumentIndex(mapping, TenantIdColumn.Name));
        }

        AddColumn<DataColumn>();

        AddIfActive(_mapping.Metadata.LastModified);
        AddIfActive(_mapping.Metadata.Version);
        AddIfActive(_mapping.Metadata.DotNetType);
        AddIfActive(_mapping.Metadata.CreatedAt);

        AddIfActive(_mapping.Metadata.CorrelationId);
        AddIfActive(_mapping.Metadata.CausationId);
        AddIfActive(_mapping.Metadata.LastModifiedBy);
        AddIfActive(_mapping.Metadata.Headers);

        AddIfActive(_mapping.Metadata.Revision);

        foreach (var field in mapping.DuplicatedFields.Where(x => !x.OnlyForSearching))
        {
            var column = AddColumn(new DuplicatedFieldColumn(field));

            // A duplicated field can opt into the primary key (e.g. to satisfy TimescaleDB's
            // requirement that a hypertable's partition column participates in the PK).
            if (field.PartOfPrimaryKey)
            {
                column.AsPrimaryKey();
            }
        }

        if (mapping.IsHierarchy())
        {
            Indexes.Add(new DocumentIndex(_mapping, SchemaConstants.DocumentTypeColumn));
            AddColumn(_mapping.Metadata.DocumentType);
        }

        if (mapping.DeleteStyle == DeleteStyle.SoftDelete)
        {
            AddColumn(_mapping.Metadata.IsSoftDeleted);

            Indexes.Add(new DocumentIndex(mapping, SchemaConstants.DeletedColumn));

            AddColumn(_mapping.Metadata.SoftDeletedAt);
        }

        // #6351: last, so it is the last column of the SELECT too. DocumentStorageDescriptorBuilder appends
        // its read binder after every other one, and the two have to agree on position.
        if (mapping.StoresBinaryData)
        {
            AddColumn(new BinaryDataColumn());
        }

        Indexes.AddRange(mapping.Indexes);

        // tenant_id should always be first
        foreach (var foreignKey in mapping.ForeignKeys)
        {
            foreignKey.TryMoveTenantIdFirst(mapping);
        }

        ForeignKeys.AddRange(mapping.ForeignKeys);

        foreach (DictionaryEntry parameter in mapping.StorageParameters)
            StorageParameters[parameter.Key] = parameter.Value;

        Partitioning = mapping.Partitioning;

        if (mapping.Partitioning != null && !mapping.IgnorePartitions)
        {
            if (mapping.Partitioning.Columns.All(HasColumn))
            {
                Partitioning = mapping.Partitioning;
            }
            else
            {
                Console.WriteLine($"Warning: Table {Identifier} is missing columns specified in the Partitioning scheme. This is probably an error in configuration");
            }
        }

        // Any column referred to in the partitioning has to be
        // part of the primary key
        if (Partitioning != null)
        {
            IgnorePartitionsInMigration = mapping.IgnorePartitions;

            // #4706: a Marten-managed LIST partitioning keeps its PARTITION BY clause but is exempt from
            // child-partition reconciliation in the generic schema diff. The per-tenant partitions are
            // created/dropped out-of-band by AddMartenManagedTenantsAsync / DeleteAllTenantDataAsync (the
            // additive path). Without this, re-applying the schema over existing data — especially under
            // sharded tenancy, where databases migrate in parallel against one shared partition manager —
            // sees the live per-tenant partitions as "unexpected" and destructively rebuilds the table
            // (CREATE _temp / copy), failing with 23514 because the rebuilt parent has no partitions.
            if (Partitioning is Weasel.Postgresql.Tables.Partitioning.ListPartitioning { PartitionManager: not null })
            {
                IgnorePartitionsInMigration = true;
            }

            foreach (var columnName in Partitioning.Columns)
            {
                var column = ModifyColumn(columnName);
                column.AsPrimaryKey();
            }
        }

        // Last, because the partitioning block above can still add columns to the key.
        //
        // Same fix as #5271 did for the natural key table, one table over and far more exposed: this
        // is every document Marten stores. The primary key constraint was left on Weasel's
        // pkey_{table}_{columns} default, which runs past PostgreSQL's 63 character limit for a
        // document type name of no great length once tenant_id joins the key under conjoined tenancy
        // -- pkey_mt_doc_bug_4679_catch_up_per_tenant_23505_tripdistance_tenant_id_id is 72.
        //
        // PostgreSQL truncates such a name rather than rejecting it, and the constraint's backing
        // index is a schema-scoped object, so two document types whose names agree for long enough
        // collide outright: 'relation "pkey_..." already exists' on the second CREATE TABLE. Shorten
        // appends a deterministic hash, which is what keeps them distinct. It is a no-op at 63
        // characters or fewer, so nothing changes for a schema that was not already being truncated.
        PrimaryKeyName = PostgresqlIdentifier.Shorten(
            $"pkey_{Identifier.Name}_{string.Join("_", PrimaryKeyColumns)}");
    }

    public Type DocumentType => _mapping.DocumentType;

    /// <summary>
    ///     marten#6420: the table of a prior version that is kept is created where it does not exist, in a new database
    ///     for instance, and never altered. The release that built it decided what it looks like, the current code
    ///     describes the table of the new version.
    /// </summary>
    public override async Task<ISchemaObjectDelta> CreateDeltaAsync(DbDataReader reader, CancellationToken ct = default)
    {
        var delta = await base.CreateDeltaAsync(reader, ct).ConfigureAwait(false);

        return _mapping.IsKeptPriorVersion && delta is TableDelta { Actual: not null }
            ? new SchemaObjectDelta(this, SchemaPatchDifference.None)
            : delta;
    }

    public void AddIfActive(MetadataColumn column)
    {
        if (column.Enabled)
        {
            AddColumn(column);
        }
    }

    public string BuildTemplate(string template)
    {
        return template
            .Replace(Migrator.SCHEMA, Identifier.Schema)
            .Replace(Migrator.TABLENAME, Identifier.Name)
            .Replace(Migrator.COLUMNS, Columns.Select(x => x.Name).Join(", "))
            .Replace(Migrator.NON_ID_COLUMNS,
                Columns.Where(x => !x.Name.EqualsIgnoreCase("id")).Select(x => x.Name).Join(", "))
            .Replace(Migrator.METADATA_COLUMNS, Columns.OfType<MetadataColumn>().Select(x => x.Name).Join(", "));
    }

    public void WriteTemplate(SqlTemplate template, TextWriter writer)
    {
        var text = template?.TableCreation;
        if (text.IsNotEmpty())
        {
            writer.WriteLine();
            writer.WriteLine(BuildTemplate(text));
        }
    }

    protected bool Equals(DocumentTable other)
    {
        return base.Equals(other);
    }

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(null, obj))
        {
            return false;
        }

        if (ReferenceEquals(this, obj))
        {
            return true;
        }

        if (obj.GetType() != GetType())
        {
            return false;
        }

        return Equals((DocumentTable)obj);
    }

    public override int GetHashCode()
    {
        return Identifier.QualifiedName.GetHashCode();
    }

    internal ISelectableColumn[] SelectColumns(StorageStyle style)
    {
        // There's some hokey stuff going here, but older code assumes that the
        // order of the selection is data, id, everything else
        var columns = Columns.OfType<ISelectableColumn>().Where(x => x.ShouldSelect(_mapping, style)).ToList();

        var id = columns.OfType<IdColumn>().SingleOrDefault();
        var data = columns.OfType<DataColumn>().Single();
        var type = columns.OfType<DocumentTypeColumn>().SingleOrDefault();
        // mt_version sits in either VersionColumn (Optimistic / [Version] Guid) or
        // RevisionColumn (Numeric / [Version] long); both occupy the same physical
        // mt_version column on the table and should land at the same canonical slot
        // in the SELECT projection. Without pulling RevisionColumn out here it falls
        // into the unstable trailing-rest list, which scrambles the column<->binder
        // pairing on conjoined-tenancy aggregates whose raw column order is
        // tenant_id, id, data, …, mt_version: the SELECT emits
        // (id, data, tenant_id, mt_version) but the closed-shape descriptor expects
        // (id, data, mt_version, tenant_id) and tenantIdBinder ends up reading bigint
        // as varchar — surfaced by build_aggregate_projection.simple_scenario and
        // Bug_3946 against MultiStreamProjection + conjoined tenancy.
        ISelectableColumn? version = columns.OfType<VersionColumn>().SingleOrDefault();
        version ??= columns.OfType<RevisionColumn>().SingleOrDefault();
        // #4614: the integer revision variant is a sibling class, not a subclass of
        // RevisionColumn — has to be matched explicitly so the version slot stays
        // canonical in the SELECT projection for IRevisioned-backed documents.
        version ??= columns.OfType<RevisionColumnInt32>().SingleOrDefault();

        var answer = new List<ISelectableColumn>();

        if (id != null)
        {
            columns.Remove(id);
            answer.Add(id);
        }

        columns.Remove(data);
        answer.Add(data);

        if (type != null)
        {
            columns.Remove(type);

            // Old code might depend on this exact ordering
            answer.Add(type);
        }

        if (version != null)
        {
            columns.Remove(version);
            answer.Add(version);
        }

        answer.AddRange(columns);

        return answer.ToArray();
    }
}
