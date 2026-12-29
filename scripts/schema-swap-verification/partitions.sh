#!/bin/bash
# marten#6519, question 3: locks held and time taken by a swap of a list partitioned document table,
# against the number of partitions. Usage: partitions.sh <container> [partition counts...]
# Runs psql inside a throwaway PostgreSQL container, in a database of its own (swap_partitions).
set -euo pipefail
container=$1; shift
counts=${*:-10 100 1000}
psql() { docker exec -i "$container" psql -U postgres -d "${db:-swap_partitions}" -X -q -v ON_ERROR_STOP=1 "$@"; }
# A new database each time: DROP SCHEMA ... CASCADE over a few thousand partitions runs out of locks too
fresh() { db=postgres psql -c "drop database if exists swap_partitions with (force)" -c "create database swap_partitions" 2>/dev/null; }
fresh

echo "$(psql -Atc "select 'server ' || current_setting('server_version') || ', max_locks_per_transaction ' || current_setting('max_locks_per_transaction') || ', max_connections ' || current_setting('max_connections')")"

# One transaction per batch of partitions: creating them all in one would itself run out of locks
build() {
  local n=$1
  fresh
  psql -c "create schema live" -c "create schema shadow" -c "create schema retired" >/dev/null
  for s in live shadow; do
    {
      echo "create table $s.mt_doc_x (tenant_id varchar not null, id uuid not null, data jsonb not null, mt_last_modified timestamptz default now(), mt_version uuid, mt_dotnet_type varchar, name varchar, primary key (tenant_id, id)) partition by list (tenant_id);"
      echo "create index mt_doc_x_idx_name on $s.mt_doc_x (name);"
      echo "create index mt_doc_x_idx_when on $s.mt_doc_x ((data ->> 'When'));"
      echo "create table $s.mt_doc_x_default partition of $s.mt_doc_x default;"
      for i in $(seq 1 "$n"); do echo "create table $s.mt_doc_x_t$i partition of $s.mt_doc_x for values in ('t$i');"; done
      for i in $(seq 1 500 "$n"); do echo "insert into $s.mt_doc_x (tenant_id, id, data, name) select 't' || i, gen_random_uuid(), '{}', '$s' from generate_series($i, least($n, $i + 499)) i;"; done
    } | psql >/dev/null
  done
}

swap() {
  psql -At <<'SQL' 2>&1
\timing off
select clock_timestamp() as t0 \gset
begin;
do $$
declare s text; list text[];
begin
  -- both lists before the first move: the names stop resolving afterwards
  select array_agg(format('alter table %s set schema retired', relid::regclass)) into list from pg_partition_tree('live.mt_doc_x');
  list := list || (select array_agg(format('alter table %s set schema live', relid::regclass)) from pg_partition_tree('shadow.mt_doc_x'));
  foreach s in array list loop execute s; end loop;
end $$;
select clock_timestamp() as t1 \gset
select 'statements ' || (select count(*) * 2 from pg_partition_tree('live.mt_doc_x')) || '; locks held ' || count(*) || ', of them on relations ' || count(*) filter (where locktype = 'relation') || ', on objects ' || count(*) filter (where locktype = 'object') || ', AccessExclusive ' || count(*) filter (where mode = 'AccessExclusiveLock') || ', fast path ' || count(*) filter (where fastpath) from pg_locks where pid = pg_backend_pid();
commit;
select clock_timestamp() as t2 \gset
select 'moving ' || round(extract(epoch from :'t1'::timestamptz - :'t0'::timestamptz) * 1000, 1) || ' ms, commit ' || round(extract(epoch from :'t2'::timestamptz - :'t1'::timestamptz) * 1000, 1) || ' ms (with the lock count query)';
select 'reads: ' || string_agg(distinct name, ',') || '; left in shadow: ' || (select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'shadow') from live.mt_doc_x where tenant_id = 't1';
SQL
}

# What a reader pays: locks taken by one pruned and one unpruned statement
reader() {
  psql -At <<'SQL' 2>&1
begin;
select count(*) from live.mt_doc_x where tenant_id = 't1' \g /dev/null
select 'reader, one tenant: ' || count(*) || ' relation locks' from pg_locks where pid = pg_backend_pid() and locktype = 'relation';
rollback;
begin;
select count(*) from live.mt_doc_x \g /dev/null
select 'reader, all tenants: ' || count(*) || ' relation locks' from pg_locks where pid = pg_backend_pid() and locktype = 'relation';
rollback;
SQL
}

# An alternative that does not grow: the document tables have a schema to themselves and the schemas are renamed
rename() {
  psql -At <<'SQL' 2>&1
select clock_timestamp() as t0 \gset
begin;
drop schema shadow;
alter schema live rename to shadow_tmp;
alter schema retired rename to live;
alter schema shadow_tmp rename to retired;
select 'schema rename instead: locks held ' || count(*) from pg_locks where pid = pg_backend_pid();
commit;
select clock_timestamp() as t2 \gset
select 'schema rename instead: ' || round(extract(epoch from :'t2'::timestamptz - :'t0'::timestamptz) * 1000, 1) || ' ms; reads: ' || string_agg(distinct name, ',') from live.mt_doc_x where tenant_id = 't1';
SQL
}

for n in $counts; do
  echo "== $n partitions and the default one, 3 indexes each"
  build "$n"
  for round in 1 2 3; do
    swap || true
    # Back again, so that every round moves the same tables: retired becomes the copy
    [ $round = 3 ] || psql -At -c "do \$\$ declare r record; begin
      for r in select relid::regclass as t from pg_partition_tree('retired.mt_doc_x') loop execute format('alter table %s set schema shadow', r.t); end loop; end \$\$" >/dev/null 2>&1 || true
  done
  reader || true
  rename || true
  psql -c "drop schema retired cascade" 2>&1 | grep ERROR | sed 's/^/drop schema retired cascade: /' || true
done
db=postgres psql -c "drop database swap_partitions with (force)"
