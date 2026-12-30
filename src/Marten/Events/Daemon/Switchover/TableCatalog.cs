#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;

namespace Marten.Events.Daemon.Switchover;

/// <summary>One table of a partition tree, or the one table of a document that isn't partitioned.</summary>
/// <param name="Table">The name of the document's table, which is the root of the tree.</param>
/// <param name="Parent">The name of the table it is a partition of. Empty for the root.</param>
/// <param name="PartitionedBy">What the table is partitioned by itself, or empty.</param>
internal sealed record TableMember(string Table, uint Oid, string Schema, string Name, string Parent, string Bound, string PartitionedBy)
{
    public bool IsRoot => Parent.Length == 0;
    public string QualifiedName => Sql.Name(Schema, Name);
}

/// <summary>A foreign key of a table outside the switch to one of its tables.</summary>
internal sealed record ReferencingKey(string Schema, string Table, string Name, string Definition, bool IsValidated, bool FromPartitionedTable, string Refers)
{
    public override string ToString() => $"{Schema}.{Table} ({Name})";
}

/// <summary>
///     marten#6519: what PostgreSQL's catalog knows about one copy of the tables. Read again at every step, because a copy
///     can stay ready for days while the live tables change.
/// </summary>
/// <remarks>
///     Partitions are read from <c>pg_inherits</c>. <c>pg_partition_tree</c> locks each partition until the end of the
///     transaction, which is what a switch with thousands of them has to avoid.
///     <c>unnest</c> stands alone on purpose. PostgreSQL takes several arrays only for the name without a schema.
/// </remarks>
internal sealed class TableCatalog
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction? _transaction;
    private readonly CancellationToken _token;

    public TableCatalog(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken token)
    {
        _connection = connection;
        _transaction = transaction;
        _token = token;
    }

    public async Task<List<T>> QueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read, params object[] parameters)
    {
        await using var command = commandFor(sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(_token).ConfigureAwait(false);
        var list = new List<T>();
        while (await reader.ReadAsync(_token).ConfigureAwait(false)) list.Add(read(reader));
        return list;
    }

    public Task<List<string>> TextsAsync(string sql, params object[] parameters)
        => QueryAsync(sql, r => r.GetString(0), parameters);

    public async Task<T?> ScalarAsync<T>(string sql, params object[] parameters)
    {
        await using var command = commandFor(sql, parameters);
        var value = await command.ExecuteScalarAsync(_token).ConfigureAwait(false);
        return value is null or DBNull ? default : (T)value;
    }

    public async Task<int> ExecuteAsync(string sql, params object[] parameters)
    {
        await using var command = commandFor(sql, parameters);
        return await command.ExecuteNonQueryAsync(_token).ConfigureAwait(false);
    }

    private NpgsqlCommand commandFor(string sql, object[] parameters)
    {
        // The caller's token and PostgreSQL's own timeouts end a statement, not the connection string's CommandTimeout
        var command = new NpgsqlCommand(sql, _connection, _transaction) { CommandTimeout = 0 };
        foreach (var value in parameters)
        {
            command.Parameters.Add(value switch
            {
                uint[] oids => new NpgsqlParameter { Value = oids, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Oid },
                uint oid => new NpgsqlParameter { Value = oid, NpgsqlDbType = NpgsqlDbType.Oid },
                _ => new NpgsqlParameter { Value = value }
            });
        }

        return command;
    }

    /// <summary>
    ///     Every table of the partition trees, a parent before its partitions. A table that doesn't exist is not in the list.
    /// </summary>
    public Task<List<TableMember>> MembersAsync(IEnumerable<SwitchoverTable> tables, TablePlace place)
    {
        var asked = tables.ToArray();
        return QueryAsync(
            """
            with recursive tree as (
                select c.oid, c.relname::text as root, ''::text collate pg_catalog."C" as parent, 0 as depth
                from unnest($1::text[], $2::text[]) as a(schema, name)
                join pg_catalog.pg_namespace n on n.nspname = a.schema
                join pg_catalog.pg_class c on c.relnamespace = n.oid and c.relname = a.name and c.relkind in ('r', 'p')
                union all
                select c.oid, t.root, p.relname::text, t.depth + 1 from tree t
                join pg_catalog.pg_inherits i on i.inhparent = t.oid
                join pg_catalog.pg_class c on c.oid = i.inhrelid
                join pg_catalog.pg_class p on p.oid = t.oid)
            select t.root, c.oid, n.nspname::text, c.relname::text, t.parent, coalesce(pg_catalog.pg_get_expr(c.relpartbound, c.oid), ''),
                   case when c.relkind = 'p' then pg_catalog.pg_get_partkeydef(c.oid) else '' end
            from tree t join pg_catalog.pg_class c on c.oid = t.oid join pg_catalog.pg_namespace n on n.oid = c.relnamespace
            order by t.depth, t.root, c.relname
            """,
            r => new TableMember(r.GetString(0), r.GetFieldValue<uint>(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6)),
            asked.Select(x => x.SchemaOf(place)).ToArray(), asked.Select(x => x.Name).ToArray());
    }

    /// <summary>
    ///     The names in use where the members would go, by anything they bring along: tables and indexes. Constraints only
    ///     have to be unique for their table.
    /// </summary>
    public Task<List<string>> NamesTakenAsync(IReadOnlyList<(uint Oid, string Schema)> arriving, uint[] leaving) => TextsAsync(
        """
        with arriving as (
            select c.relname, a.schema from unnest($1::oid[], $2::text[]) as a(oid, schema) join pg_catalog.pg_class c on c.oid = a.oid
            union
            select i.relname, a.schema from unnest($1::oid[], $2::text[]) as a(oid, schema)
            join pg_catalog.pg_index x on x.indrelid = a.oid join pg_catalog.pg_class i on i.oid = x.indexrelid)
        select n.nspname || '.' || c.relname from pg_catalog.pg_class c join pg_catalog.pg_namespace n on n.oid = c.relnamespace
        join arriving a on a.schema = n.nspname and a.relname = c.relname
        where c.oid <> all($3) and not exists (select 1 from pg_catalog.pg_index x where x.indexrelid = c.oid and x.indrelid = any($3))
        order by 1
        """, arriving.Select(x => x.Oid).ToArray(), arriving.Select(x => x.Schema).ToArray(), leaving);

    /// <summary>
    ///     Objects that hold on to the table itself and not to its name, so they would go on with the old one. First what
    ///     kind, then PostgreSQL's own description.
    /// </summary>
    public Task<List<(string Kind, string Description)>> HoldersAsync(uint[] members) => QueryAsync(
        $"""
        select distinct kind, description from (
            select 'trigger' as kind, pg_catalog.pg_describe_object('pg_catalog.pg_trigger'::pg_catalog.regclass, t.oid, 0) as description
            from pg_catalog.pg_trigger t where t.tgrelid = any($1) and not t.tgisinternal and t.tgparentid = 0
            union all
            select 'rule', pg_catalog.pg_describe_object('pg_catalog.pg_rewrite'::pg_catalog.regclass, r.oid, 0)
            from pg_catalog.pg_rewrite r where r.ev_class = any($1)
            union all
            select case d.classid when 'pg_catalog.pg_rewrite'::pg_catalog.regclass then 'view' when 'pg_catalog.pg_proc'::pg_catalog.regclass then 'parsed-function'
                                  when 'pg_catalog.pg_policy'::pg_catalog.regclass then 'policy' else 'dependent-object' end,
                   pg_catalog.pg_describe_object(d.classid, d.objid, d.objsubid)
            from pg_catalog.pg_depend d
            where d.deptype = 'n'
              and ((d.refclassid = 'pg_catalog.pg_class'::pg_catalog.regclass and d.refobjid = any($1))
                or (d.refclassid = 'pg_catalog.pg_type'::pg_catalog.regclass and d.refobjid in (
                    select y.oid from pg_catalog.pg_type y join pg_catalog.pg_class c on y.typrelid = c.oid where c.oid = any($1)
                    union select y.typarray from pg_catalog.pg_type y where y.typrelid = any($1) and y.typarray <> 0)))
              and d.classid <> 'pg_catalog.pg_constraint'::pg_catalog.regclass
              and not (d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass and (d.objid = any($1)
                   or exists (select 1 from pg_catalog.pg_index x where x.indexrelid = d.objid and x.indrelid = any($1))))
              and not (d.classid = 'pg_catalog.pg_type'::pg_catalog.regclass)
              and not (d.classid = 'pg_catalog.pg_rewrite'::pg_catalog.regclass and d.objid in (select oid from pg_catalog.pg_rewrite where ev_class = any($1)))
              and not (d.classid = 'pg_catalog.pg_policy'::pg_catalog.regclass and d.objid in (select oid from pg_catalog.pg_policy where polrelid = any($1)))
              and not (d.classid = 'pg_catalog.pg_trigger'::pg_catalog.regclass)
              and not (d.classid = 'pg_catalog.pg_publication_rel'::pg_catalog.regclass)
              and not (d.classid = 'pg_catalog.pg_attrdef'::pg_catalog.regclass)
              and not (d.classid = 'pg_catalog.pg_statistic_ext'::pg_catalog.regclass)
            union all
            select 'publication', 'publication ' || p.pubname from pg_catalog.pg_publication p
            where p.puballtables or exists (select 1 from pg_catalog.pg_publication_rel r where r.prpubid = p.oid and r.prrelid = any($1))
            {(_connection.PostgreSqlVersion.Major >= 15 ? "or exists (select 1 from pg_catalog.pg_publication_namespace s join pg_catalog.pg_class c on c.relnamespace = s.pnnspid where s.pnpubid = p.oid and c.oid = any($1))" : "")}
        ) held order by 1, 2
        """,
        r => (r.GetString(0), r.GetString(1)), members);

    /// <summary>Column by column what has to be the same on both sides, because old and new code meet both tables.</summary>
    public Task<List<string>> ColumnsAsync(uint table) => TextsAsync(
        """
        select a.attname || ' ' || pg_catalog.format_type(a.atttypid, a.atttypmod) || case when a.attnotnull then ' not null' else '' end
               || case when a.attgenerated <> '' then ' generated ' || pg_catalog.pg_get_expr(d.adbin, d.adrelid) else '' end
        from pg_catalog.pg_attribute a left join pg_catalog.pg_attrdef d on d.adrelid = a.attrelid and d.adnum = a.attnum
        where a.attrelid = $1 and a.attnum > 0 and not a.attisdropped order by 1
        """, table);

    /// <summary>Indexes that no constraint owns, and constraints.</summary>
    public Task<List<string>> IndexesAndConstraintsAsync(uint table) => TextsAsync(
        """
        select pg_catalog.pg_get_indexdef(x.indexrelid) from pg_catalog.pg_index x
        where x.indrelid = $1 and not exists (select 1 from pg_catalog.pg_constraint k where k.conindid = x.indexrelid and k.conrelid = $1)
        union all
        select 'constraint ' || k.conname || ' ' || pg_catalog.pg_get_constraintdef(k.oid) from pg_catalog.pg_constraint k
        where k.conrelid = $1 and k.contype in ('p', 'u', 'x', 'c', 'f')
        order by 1
        """, table);

    /// <summary>Row level security: the flags and every policy. A copy without them would show rows to the wrong tenant.</summary>
    public Task<List<string>> RowSecurityAsync(uint table) => TextsAsync(
        """
        select 'row security ' || relrowsecurity || ', forced ' || relforcerowsecurity from pg_catalog.pg_class where oid = $1
        union all
        select pg_catalog.format('policy %s %s %s %s %s %s', p.polname, p.polcmd, p.polpermissive,
               (select pg_catalog.string_agg(case r when 0 then 'public' else pg_catalog.pg_get_userbyid(r)::text end, ',' order by r) from unnest(p.polroles) r),
               pg_catalog.pg_get_expr(p.polqual, p.polrelid), pg_catalog.pg_get_expr(p.polwithcheck, p.polrelid))
        from pg_catalog.pg_policy p where p.polrelid = $1 order by 1
        """, table);

    /// <summary>
    ///     Foreign keys to the members from tables that aren't switched with them. A key between two tables of the switch
    ///     moves along with both. The definition names both tables in full, because the caller has emptied the search path.
    /// </summary>
    public Task<List<ReferencingKey>> ReferencingKeysAsync(uint[] members) => QueryAsync(
        """
        select n.nspname::text, c.relname::text, k.conname::text, pg_catalog.pg_get_constraintdef(k.oid), k.convalidated, c.relkind = 'p', r.relname::text
        from pg_catalog.pg_constraint k join pg_catalog.pg_class c on c.oid = k.conrelid join pg_catalog.pg_namespace n on n.oid = c.relnamespace
        join pg_catalog.pg_class r on r.oid = k.confrelid
        where k.contype = 'f' and k.conparentid = 0 and k.confrelid = any($1) and k.conrelid <> all($1) order by 1, 2, 3
        """,
        r => new ReferencingKey(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetBoolean(5), r.GetString(6)),
        members);

    /// <summary>Foreign keys from one of these tables to another of them, or to itself: whose it is, its name, and to which.</summary>
    public Task<List<(uint From, string Name, uint To)>> KeysBetweenAsync(uint[] roots) => QueryAsync(
        """
        select k.conrelid, k.conname::text, k.confrelid from pg_catalog.pg_constraint k
        where k.contype = 'f' and k.conparentid = 0 and k.conrelid = any($1) and k.confrelid = any($1) order by 1, 2
        """, r => (r.GetFieldValue<uint>(0), r.GetString(1), r.GetFieldValue<uint>(2)), roots);

    /// <summary>
    ///     The statements that give one copy the owner and the rights of another, table by table. What the copy has of its
    ///     own is taken away first: a right that was revoked on the live table must not come back with the copy.
    /// </summary>
    public Task<List<string>> StatementsToCopyRightsAsync(IReadOnlyList<(uint From, uint To)> tables) => TextsAsync(
        """
        with pairs as (
            select s.oid as source, t.oid as target, s.relowner as owner, t.relowner as target_owner, s.relacl as acl, t.relacl as target_acl,
                   s.relacl is distinct from t.relacl or s.relowner <> t.relowner as differs,
                   pg_catalog.format('%I.%I', n.nspname, t.relname) as name
            from unnest($1::oid[], $2::oid[]) as a(source, target)
            join pg_catalog.pg_class s on s.oid = a.source join pg_catalog.pg_class t on t.oid = a.target
            join pg_catalog.pg_namespace n on n.oid = t.relnamespace),
        columns as (
            select p.*, ta.attname, ta.attacl as target_attacl, sa.attacl from pairs p
            join pg_catalog.pg_attribute ta on ta.attrelid = p.target and ta.attnum > 0 and not ta.attisdropped
            left join pg_catalog.pg_attribute sa on sa.attrelid = p.source and sa.attname = ta.attname and sa.attnum > 0 and not sa.attisdropped
            where p.differs or sa.attacl is distinct from ta.attacl)
        select statement from (
            select 1 as step, name, pg_catalog.format('revoke all on %s from %s', p.name, case g.grantee when 0 then 'public' else pg_catalog.quote_ident(pg_catalog.pg_get_userbyid(g.grantee)) end) as statement
            from pairs p cross join lateral pg_catalog.aclexplode(p.target_acl) g where p.differs and g.grantee <> p.target_owner
            union
            select 1, name, pg_catalog.format('revoke all (%I) on %s from %s', c.attname, c.name, case g.grantee when 0 then 'public' else pg_catalog.quote_ident(pg_catalog.pg_get_userbyid(g.grantee)) end)
            from columns c cross join lateral pg_catalog.aclexplode(c.target_attacl) g
            union
            select 2, name, pg_catalog.format('alter table %s owner to %I', p.name, pg_catalog.pg_get_userbyid(p.owner)) from pairs p where p.owner <> p.target_owner
            union
            select 3, name, pg_catalog.format('grant %s on %s to %s%s', g.privilege_type, p.name, case g.grantee when 0 then 'public' else pg_catalog.quote_ident(pg_catalog.pg_get_userbyid(g.grantee)) end,
                   case when g.is_grantable then ' with grant option' else '' end)
            from pairs p cross join lateral pg_catalog.aclexplode(p.acl) g where p.differs and g.grantee <> p.owner
            union
            select 3, name, pg_catalog.format('grant %s (%I) on %s to %s%s', g.privilege_type, c.attname, c.name, case g.grantee when 0 then 'public' else pg_catalog.quote_ident(pg_catalog.pg_get_userbyid(g.grantee)) end,
                   case when g.is_grantable then ' with grant option' else '' end)
            from columns c cross join lateral pg_catalog.aclexplode(c.attacl) g
        ) s order by step, name, statement
        """, tables.Select(x => x.From).ToArray(), tables.Select(x => x.To).ToArray());

    /// <summary>The members this session may not move, because it is neither their owner nor a member of the owner's role.</summary>
    public Task<List<string>> NotOwnedAsync(uint[] members) => TextsAsync(
        """
        select pg_catalog.format('%s.%s (owner %s)', n.nspname, c.relname, pg_catalog.pg_get_userbyid(c.relowner)) from pg_catalog.pg_class c
        join pg_catalog.pg_namespace n on n.oid = c.relnamespace where c.oid = any($1) and not pg_catalog.pg_has_role(c.relowner, 'USAGE') order by 1
        """, members);

    /// <summary>The schemas of the switch that are missing, or in which this session may not create anything.</summary>
    public Task<List<string>> SchemasNotUsableAsync(IEnumerable<string> schemas) => TextsAsync(
        """
        select a.schema || case when n.oid is null then ' (missing)' else ' (no CREATE right)' end
        from unnest($1::text[]) as a(schema) left join pg_catalog.pg_namespace n on n.nspname = a.schema
        where n.oid is null or not pg_catalog.has_schema_privilege(n.oid, 'CREATE') order by 1
        """, new object[] { schemas.Distinct().ToArray() });

    /// <summary>Who holds a lock on the tables.</summary>
    public Task<List<string>> HoldingLocksAsync(uint[] members) => TextsAsync(
        """
        select distinct pg_catalog.format('pid %s, %s, user %s, application "%s", %s%s', coalesce(l.pid::text, 'none (prepared transaction)'),
               coalesce(a.backend_type, 'unknown'), coalesce(a.usename::text, '?'), coalesce(a.application_name, ''), coalesce(a.state, 'no state visible'),
               case when a.xact_start is null then '' else ', transaction open for ' || pg_catalog.date_trunc('second', pg_catalog.clock_timestamp() - a.xact_start)::text end)
        from pg_catalog.pg_locks l left join pg_catalog.pg_stat_activity a on a.pid = l.pid
        where l.locktype = 'relation' and l.database = (select oid from pg_catalog.pg_database where datname = pg_catalog.current_database())
          and l.relation = any($1) and l.granted and l.pid is distinct from pg_catalog.pg_backend_pid() order by 1
        """, members);

    public static uint[] Oids(IEnumerable<TableMember> members) => members.Select(x => x.Oid).ToArray();
}
