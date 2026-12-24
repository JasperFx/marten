#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Projections;
using Marten.Storage.Metadata;
using Weasel.Postgresql.Tables;

namespace Marten.Schema;

/// <summary>
///     marten#6420: makes the mapping of the current code fit the table of the prior version of a projection, which an
///     earlier release built and which is never altered. That table is the definition of what the prior version stores.
/// </summary>
internal static class PriorVersionMapping
{
    /// <summary>
    ///     The columns of the mapping that a table does not have, or has with another type. What they hold is in the JSON
    ///     too, so the prior version can do without them.
    /// </summary>
    /// <exception cref="InvalidProjectionException">The current code cannot write to the table without altering it</exception>
    public static IEnumerable<string> ColumnsToLeaveOut(DocumentMapping mapping, Table existing)
    {
        var expected = mapping.Schema.Table;
        var problems = new List<string>();
        var leaveOut = new List<string>();

        foreach (var column in expected.Columns)
        {
            var actual = existing.ColumnFor(column.Name);
            if (actual != null && actual.Equals(column)) continue;

            if (!canLeaveOut(mapping, column))
            {
                problems.Add(actual == null
                    ? $"it has no column '{column.Name}'"
                    : $"its column '{column.Name}' is of type {actual.Type} instead of {column.Type}");
                continue;
            }

            leaveOut.Add(column.Name);
        }

        problems.AddRange(existing.Columns
            .Where(x => !x.AllowNulls && x.DefaultExpression.IsEmpty() && x.ComputedExpression.IsEmpty())
            .Where(x => !expected.HasColumn(x.Name) || leaveOut.Contains(x.Name))
            .Select(x => $"its column '{x.Name}' does not allow nulls, and the current code does not write it"));

        if (problems.Count > 0)
        {
            throw new InvalidProjectionException(
                $"The prior version of the projection of {mapping.DocumentType.FullNameInCode()} cannot be kept, because the current code cannot write to its table {existing.Identifier.QualifiedName}: {problems.Join(", ")}. The table of a prior version is never altered. Move to this version with a separate deployment of the new release instead.");
        }

        return leaveOut;
    }

    private static bool canLeaveOut(DocumentMapping mapping, TableColumn column)
    {
        return !column.IsPrimaryKey &&
               (mapping.DuplicatedFields.Any(x => !x.OnlyForSearching && x.ColumnName.EqualsIgnoreCase(column.Name)) ||
                optionalMetadata(mapping).Any(x => x.Name == column.Name));
    }

    // Everything Marten can store a document without
    private static IEnumerable<MetadataColumn> optionalMetadata(DocumentMapping mapping)
    {
        var metadata = mapping.Metadata;
        return
        [
            metadata.LastModified, metadata.CreatedAt, metadata.DotNetType, metadata.CausationId,
            metadata.CorrelationId, metadata.LastModifiedBy, metadata.Headers
        ];
    }

    /// <summary>
    ///     An index that was added to the mapping itself, like a vector index, is not in the configuration that a mapping
    ///     is built from. Without this it would be gone when the mapping is built again.
    /// </summary>
    public static void TakeOverIndexes(DocumentMapping before, DocumentMapping after)
    {
        after.Indexes.AddRange(before.Indexes.Where(x => after.Indexes.All(index => index.Name != x.Name)).ToArray());

        if (before.NewVersion != null && after.NewVersion != null)
        {
            TakeOverIndexes(before.NewVersion, after.NewVersion);
        }
    }

    /// <summary>
    ///     Do without columns: read them from the JSON, and do not write them. Has to happen before the table and the
    ///     storage of the mapping are built.
    /// </summary>
    public static void LeaveOut(DocumentMapping mapping, IReadOnlySet<string> columns)
    {
        if (columns.Count == 0) return;

        foreach (var field in mapping.DuplicatedFields.Where(x => columns.Contains(x.ColumnName.ToLowerInvariant()))
                     .ToArray())
        {
            mapping.StopDuplicating(field);
        }

        foreach (var column in optionalMetadata(mapping).Where(x => columns.Contains(x.Name)))
        {
            column.Enabled = false;
        }

        // These only matter where the table does not exist yet, in the database of a new tenant for instance
        mapping.Indexes.RemoveAll(x => x is DocumentIndex index && index.Columns!.Any(columns.Contains));
        mapping.ForeignKeys.RemoveAll(x => x.ColumnNames.Any(columns.Contains));
    }

    /// <summary>
    ///     Both tables exist at the same time, and the name of an index is unique in a schema. A name Marten derives has
    ///     the table name in it. A name that was given by hand needs the version in it, and then this gives the prior
    ///     version the name it had when that version was the current one.
    /// </summary>
    public static void SeparateIndexNames(DocumentMapping prior, DocumentMapping current, uint priorVersion,
        uint currentVersion)
    {
        var names = current.Indexes.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var index in prior.Indexes.Where(x => names.Contains(x.Name)).ToArray())
        {
            var renamed = Regex.Replace(index.Name, $"(?<![0-9]){currentVersion}(?![0-9])", priorVersion.ToString());
            if (renamed == index.Name)
            {
                throw new InvalidProjectionException(
                    $"The index '{index.Name}' of {prior.DocumentType.FullNameInCode()} would have the same name for version {currentVersion} and version {priorVersion} of its projection. Both tables exist while the prior version is kept, so put the version in the name, for example '{index.Name}_{currentVersion}', or leave the name out.");
            }

            index.Name = renamed;
        }
    }
}
