#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Projections;
using Marten.Events.Schema;
using Marten.Linq;
using Marten.Schema;
using Marten.Services;
using Marten.Storage;
using Npgsql;
using Weasel.Core;
using Weasel.Postgresql;

namespace Marten;

// marten#6420: removing a projection version that is not used any more. Whether that is allowed, and in which order the
// databases go, is decided by ProjectionVersionCleanup. This knows what a version consists of here, and how to remove it.
public partial class DocumentStore: IProjectionVersionCleaner
{
    IReadOnlyList<ProjectionVersionContents> IProjectionVersionCleaner.DescribeKeptVersions() =>
        Options.Projections.All.Where(x => x.PriorVersion.HasValue)
            .SelectMany(x => new[] { contentsOfPrior(x), contentsOfCurrent(x) }).ToArray();

    ProjectionVersionContents IProjectionVersionCleaner.DescribeVersion(string projectionName, uint version)
    {
        var source = Options.Projections.All.FirstOrDefault(x => x.Name.EqualsIgnoreCase(projectionName));
        if (source == null) return new ProjectionVersionContents(projectionName, version);
        if (version == source.PriorVersion) return contentsOfPrior(source);
        if (version == source.Version) return contentsOfCurrent(source);

        // An earlier version, or one that was given up. As far as its members are still there, the names of their
        // tables follow from the version
        var members = membersOf(source);
        return new ProjectionVersionContents(source.Name, version)
        {
            MemberNames = source is CompositeProjection ? members.Select(x => x.Name).ToArray() : [],
            Tables = members.SelectMany(ProjectionOptions.DocumentTypesOf).Distinct()
                .Select(x => tableOf(source, x, version))
                .Concat(sliceIndexOf(source, version)).ToArray()
        };
    }

    private static IReadOnlyList<IProjectionSource<IDocumentOperations, IQuerySession>> membersOf(
        IProjectionSource<IDocumentOperations, IQuerySession> source) =>
        source is CompositeProjection composite ? composite.AllProjections() : [source];

    private ProjectionVersionContents contentsOfCurrent(IProjectionSource<IDocumentOperations, IQuerySession> source)
    {
        var members = membersOf(source);
        return new ProjectionVersionContents(source.Name, source.Version)
        {
            MemberNames = source is CompositeProjection ? members.Select(x => x.Name).ToArray() : [],
            Tables = members.SelectMany(ProjectionOptions.DocumentTypesOf).Distinct()
                .Select(x => Options.Storage.MappingFor(x))
                .Select(x => (x.NewVersion ?? x).TableName.QualifiedName)
                .Concat(members.SelectMany(ProjectionOptions.TablesOf))
                .Concat(sliceIndexOf(source, source.Version)).Distinct().ToArray()
        };
    }

    private ProjectionVersionContents contentsOfPrior(IProjectionSource<IDocumentOperations, IQuerySession> source)
    {
        var composite = source as CompositeProjection;
        var members = composite?.PriorProjections() ?? [source];
        return new ProjectionVersionContents(source.Name, source.PriorVersion!.Value)
        {
            MemberNames = composite == null
                ? []
                : members.Select(x => x.Name).Concat(composite.AbandonedPriorMembers).ToArray(),
            Tables = members.SelectMany(ProjectionOptions.DocumentTypesOf).Distinct()
                .Select(x => Options.Storage.MappingFor(x).TableName.QualifiedName)
                .Concat(members.SelectMany(ProjectionOptions.TablesOf))
                .Concat(sliceIndexOf(source, source.PriorVersion.Value)).Distinct().ToArray()
        };
    }

    private string tableOf(IProjectionSource<IDocumentOperations, IQuerySession> source, Type documentType, uint version)
    {
        var mapping = Options.Storage.BuildWithoutVersion(documentType);
        var isVersioned = membersOf(source).Any(x => x is IAggregateProjection aggregate && aggregate.AggregateType == documentType)
            ? version > 1
            : source is CompositeProjection composite && composite.HasOwnTableFor(documentType, version);

        if (isVersioned) mapping.Alias += "_" + version;
        return mapping.TableName.QualifiedName;
    }

    private IEnumerable<string> sliceIndexOf(IProjectionSource<IDocumentOperations, IQuerySession> source, uint version) =>
        source.Options.SliceIndex == null
            ? []
            : [$"{Events.DatabaseSchemaName}.{SliceIndexTable.NameFor(source.Name, version)}"];

    // Whatever this release uses, for any reason, is not the leftover of an earlier version
    private HashSet<string> tablesInUse(IMartenDatabase database)
    {
        Options.Storage.BuildAllMappings();
        return Options.Storage.AllActiveFeatures(database).SelectMany(x => x.Objects).SelectMany(x => x.AllNames())
            .Select(x => x.QualifiedName).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    async Task<ProjectionVersionRemains> IProjectionVersionCleaner.FindRemainsAsync(IEventDatabase database,
        ProjectionVersionContents contents, CancellationToken token)
    {
        var marten = (MartenDatabase)database;
        var items = new List<ProjectionVersionRemnant>();
        var inUse = tablesInUse(marten);
        var names = contents.AllNames();

        await using var conn = marten.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        foreach (var (name, size, partitions) in await findTablesAsync(conn,
                     contents.Tables.Where(x => !inUse.Contains(x)).ToArray(), token).ConfigureAwait(false))
        {
            items.Add(new ProjectionVersionRemnant("table", name,
                partitions == 0 ? size : $"{size} in {partitions} partitions"));
        }

        var notRecognized = (await findLookalikesAsync(conn, contents, token).ConfigureAwait(false))
            .Where(x => !inUse.Contains(x) && !contents.Tables.Contains(x, StringComparer.OrdinalIgnoreCase)).ToArray();

        var positions = new List<ProjectionPosition>();
        TimeSpan? silentFor = null;
        if (await tableExistsAsync(conn, Events.ProgressionTable.QualifiedName, token).ConfigureAwait(false))
        {
            (positions, silentFor) = await findProgressAsync(conn, names, contents.Version, token).ConfigureAwait(false);
            items.AddRange(positions.GroupBy(x => x.Name.Name)
                .Select(x => new ProjectionVersionRemnant("progression", x.Key, rows(x.Count()))));
        }

        if (await tableExistsAsync(conn, deadLetterTable, token).ConfigureAwait(false))
        {
            await using var session = QuerySession(forCleanup(marten));
            foreach (var name in names)
            {
                var count = await deadLettersOf(session.Query<DeadLetterEvent>(), name, contents.Version)
                    .CountAsync(token).ConfigureAwait(false);
                if (count > 0) items.Add(new ProjectionVersionRemnant("dead letters", name, rows(count)));
            }
        }

        if (await tableExistsAsync(conn, parkedTable, token).ConfigureAwait(false))
        {
            await using var command = conn.CreateCommand(
                    $"select projection_name, count(*) from {parkedTable} where lower(projection_name) = any(:names) and projection_version = :version group by projection_name order by 1")
                .With("names", names.Select(x => x.ToLowerInvariant()).ToArray())
                .With("version", (int)contents.Version);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                items.Add(new ProjectionVersionRemnant("parked identities",
                    await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false),
                    rows(await reader.GetFieldValueAsync<long>(1, token).ConfigureAwait(false))));
            }
        }

        return new ProjectionVersionRemains(database.Identifier, items)
        {
            Positions = positions, SilentFor = silentFor, NotRecognized = notRecognized
        };

        static string rows(long count) => count == 1 ? "1 row" : $"{count} rows";
    }

    async Task IProjectionVersionCleaner.RemoveAsync(IEventDatabase database, ProjectionVersionContents contents,
        CancellationToken token)
    {
        var marten = (MartenDatabase)database;
        var names = contents.AllNames();
        var inUse = tablesInUse(marten);

        await using var conn = marten.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        var tables = (await findTablesAsync(conn, contents.Tables.Where(x => !inUse.Contains(x)).ToArray(), token)
            .ConfigureAwait(false)).Select(x => x.Name).ToArray();

        // The documents of one version can refer to each other. Without CASCADE, something that somebody else made on top
        // of these tables stops this instead of disappearing with them.
        foreach (var statement in await listAsync(conn,
                     "select format('alter table %s drop constraint %I', conrelid::regclass, conname) from pg_constraint where contype = 'f' and conparentid = 0 and conrelid = any(:tables::regclass[])",
                     tables, token).ConfigureAwait(false))
        {
            await conn.CreateCommand(statement).ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        // One at a time, partitions too: a table with a partition for each of hundreds of tenants takes more locks in one
        // transaction than a server has room for. It also is what makes it possible to go on after a failure.
        foreach (var table in tables)
        {
            foreach (var partition in await listAsync(conn,
                         "select relid::regclass::text from unnest(:tables::regclass[]) as root cross join lateral pg_partition_tree(root) where level > 0 order by level desc, 1",
                         [table], token).ConfigureAwait(false))
            {
                await conn.CreateCommand($"drop table if exists {partition}").ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            await conn.CreateCommand($"drop table if exists {table}").ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        // Together, and last: this is how the version is found
        await using var session = LightweightSession(forCleanup(marten));
        if (await tableExistsAsync(conn, deadLetterTable, token).ConfigureAwait(false))
        {
            var version = (uint?)contents.Version;
            foreach (var name in names)
            {
                session.DeleteWhere<DeadLetterEvent>(x =>
                    x.ProjectionName.EqualsIgnoreCase(name) && x.ProjectionVersion == version);
            }
        }

        if (await tableExistsAsync(conn, parkedTable, token).ConfigureAwait(false))
        {
            session.QueueSqlCommand(
                $"delete from {parkedTable} where lower(projection_name) = any(?) and projection_version = ?",
                names.Select(x => x.ToLowerInvariant()).ToArray(), (int)contents.Version);
        }

        if (await tableExistsAsync(conn, Events.ProgressionTable.QualifiedName, token).ConfigureAwait(false))
        {
            var (positions, _) = await findProgressAsync(conn, names, contents.Version, token).ConfigureAwait(false);
            session.QueueSqlCommand($"delete from {Events.ProgressionTable} where name = any(?)",
                (object)positions.Select(x => x.Name.Identity).ToArray());
        }

        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    private string parkedTable => $"{Events.DatabaseSchemaName}.{ParkedIdentitiesTable.Name}";

    private string deadLetterTable => Options.Storage.MappingFor(typeof(DeadLetterEvent)).TableName.QualifiedName;

    private static SessionOptions forCleanup(IMartenDatabase database)
    {
        var options = SessionOptions.ForDatabase(database);
        options.AllowAnyTenant = true;
        return options;
    }

    // One that was recorded before dead letters had a version can be of any version
    private static IQueryable<DeadLetterEvent> deadLettersOf(IQueryable<DeadLetterEvent> events, string name, uint version)
    {
        var recorded = (uint?)version;
        return events.Where(x => x.ProjectionName.EqualsIgnoreCase(name) && x.ProjectionVersion == recorded);
    }

    private static async Task<bool> tableExistsAsync(NpgsqlConnection conn, string name, CancellationToken token) =>
        await conn.CreateCommand("select to_regclass(:name) is not null").With("name", name)
            .ExecuteScalarAsync(token).ConfigureAwait(false) is true;

    private static async Task<IReadOnlyList<string>> listAsync(NpgsqlConnection conn, string sql, string[] tables,
        CancellationToken token)
    {
        var values = new List<string>();
        await using var command = conn.CreateCommand(sql).With("tables", tables);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            values.Add(await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false));
        }

        return values;
    }

    private static async Task<IReadOnlyList<(string Name, string Size, long Partitions)>> findTablesAsync(
        NpgsqlConnection conn, string[] tables, CancellationToken token)
    {
        var found = new List<(string, string, long)>();
        await using var command = conn.CreateCommand(
            """
            select name, pg_size_pretty(pg_total_relation_size(root) + coalesce(sum(pg_total_relation_size(relid)), 0)), count(relid)
            from (select name, to_regclass(name) as root from unnest(:tables) as name) as wanted
              left join lateral (select relid from pg_partition_tree(root) where level > 0) as tree on true
            where root is not null
            group by name, root order by name
            """).With("tables", tables);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            found.Add((await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false),
                await reader.GetFieldValueAsync<string>(1, token).ConfigureAwait(false),
                await reader.GetFieldValueAsync<long>(2, token).ConfigureAwait(false)));
        }

        return found;
    }

    // Document tables that are named after the same version, in the schemas this version is in
    private async Task<IReadOnlyList<string>> findLookalikesAsync(NpgsqlConnection conn,
        ProjectionVersionContents contents, CancellationToken token)
    {
        if (contents.Version <= 1) return [];

        var schemas = contents.Tables.Select(x => x.Split('.')[0]).Append(Options.DatabaseSchemaName).Distinct().ToArray();
        return await listAsync(conn,
            $"select schemaname || '.' || tablename from pg_tables join pg_class on relname = tablename and relnamespace = schemaname::regnamespace where not relispartition and schemaname = any(:tables) and tablename ~ '^{SchemaConstants.TablePrefix}.*_{contents.Version}$' order by 1",
            schemas, token).ConfigureAwait(false);
    }

    private async Task<(List<ProjectionPosition> Positions, TimeSpan? SilentFor)> findProgressAsync(NpgsqlConnection conn,
        IReadOnlyList<string> names, uint version, CancellationToken token)
    {
        var positions = new List<ProjectionPosition>();
        TimeSpan? silentFor = null;

        await using var command = conn.CreateCommand(
                $"select p.name, coalesce(last_seq_id, 0), clock_timestamp() - last_updated from {Events.ProgressionTable} as p where exists (select 1 from unnest(:names) as wanted where starts_with(lower(p.name), wanted || ':')) order by 1")
            .With("names", names.Select(x => x.ToLowerInvariant()).ToArray());
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var identity = await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false);
            if (!ShardName.TryParse(identity, out var name) || name == null || name.Version != version ||
                !names.Contains(name.Name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            positions.Add(new ProjectionPosition(name, await reader.GetFieldValueAsync<long>(1, token).ConfigureAwait(false)));
            if (await reader.IsDBNullAsync(2, token).ConfigureAwait(false)) continue;

            var age = await reader.GetFieldValueAsync<TimeSpan>(2, token).ConfigureAwait(false);
            if (silentFor == null || age < silentFor) silentFor = age;
        }

        return (positions, silentFor);
    }
}
