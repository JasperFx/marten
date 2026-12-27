using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using JasperFx.Core;
using Marten.Storage;
using Marten.Storage.Metadata;
using Weasel.Core;
using Weasel.Core.Migrations;

namespace Marten.Schema;

internal class DocumentSchema: IFeatureSchema
{
    private readonly DocumentMapping _mapping;

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Reads the BinaryData property of an IBinaryDocument document type. Document types are preserved at the StoreOptions / Schema.For<T>() boundary per the AOT publishing guide, and the property implements an interface member, so it is kept with the type.")]
    public DocumentSchema(DocumentMapping mapping)
    {
        _mapping = mapping;

        Table = new DocumentTable(_mapping);

        foreach (var metadataColumn in Table.Columns.OfType<MetadataColumn>())
            metadataColumn.RegisterForLinqSearching(mapping);

        // #6351: the payload is not in the JSON, so a LINQ reference to it has to read the mt_binary column
        if (mapping.StoresBinaryData &&
            mapping.DocumentType.GetProperty(nameof(JasperFx.IBinaryDocument.BinaryData)) is { } binaryData &&
            binaryData.PropertyType == typeof(byte[]))
        {
            mapping.DuplicateField([binaryData], pgType: "bytea", columnName: SchemaConstants.BinaryDataColumn)
                .OnlyForSearching = true;
        }
    }

    public DocumentTable Table { get; }

    public IEnumerable<Type> DependentTypes()
    {
        // Document tables still depend on the mt_immutable_* helper
        // functions (used by computed indexes, duplicated date fields,
        // etc.). The old mt_upsert_* / mt_insert_* / mt_update_* /
        // mt_overwrite_* Postgres functions are gone (#4404) but
        // SystemFunctions is broader than just that family.
        yield return typeof(SystemFunctions);
        foreach (var referencedType in _mapping.ReferencedTypes()) yield return referencedType;

        // #6454: a snapshot that takes its version from the matching stream reads mt_streams in its insert
        // and upsert, so ensuring its storage has to ensure the event store's tables as well
        if (_mapping.UseVersionFromMatchingStream)
        {
            yield return typeof(JasperFx.Events.IEvent);
        }
    }

    public ISchemaObject[] Objects => toSchemaObjects().ToArray();
    public Type StorageType => _mapping.DocumentType;
    public string Identifier => _mapping.Alias.ToLowerInvariant();
    public Migrator Migrator => _mapping.StoreOptions.Advanced.Migrator;

    public void WritePermissions(Migrator rules, TextWriter writer)
    {
        var template = _mapping.DdlTemplate.IsNotEmpty()
            ? rules.TemplateFor(_mapping.DdlTemplate.ToLowerInvariant())
            : rules.TemplateFor("default");

        Table.WriteTemplate(template, writer);

        ((IFeatureSchema?)_mapping.NewVersion?.Schema)?.WritePermissions(rules, writer);
    }

    public bool IsActive(StoreOptions options)
    {
        return true;
    }

    private IEnumerable<ISchemaObject> toSchemaObjects()
    {
        yield return Table;

        if (_mapping.TenancyStyle == TenancyStyle.Conjoined)
        {
            var (enabled, settingName) = _mapping.ResolveRowLevelSecurity();
            yield return new RlsPolicySchemaObject(
                _mapping.TableName,
                enabled ? settingName : null) { OnlyForNewTable = _mapping.IsKeptPriorVersion };
        }

        // marten#6420: one document type, and two tables while its projection keeps the prior version
        if (_mapping.NewVersion != null)
        {
            foreach (var schemaObject in _mapping.NewVersion.Schema.toSchemaObjects()) yield return schemaObject;
        }
    }
}
