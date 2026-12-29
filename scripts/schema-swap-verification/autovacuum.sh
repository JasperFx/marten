#!/bin/bash
# marten#6519: a swap with a short lock_timeout against an autovacuum of the live table.
# Usage: autovacuum.sh <container>. Changes autovacuum_naptime of that server.
set -euo pipefail
container=$1
psql() { docker exec -i "$container" psql -U postgres -d marten_testing -X -q -At "$@"; }

psql -c "alter system set autovacuum_naptime = '1s'" -c "select pg_reload_conf()" >/dev/null
psql <<'SQL' >/dev/null
set client_min_messages = error;
drop schema if exists av_live cascade; drop schema if exists av_shadow cascade; drop schema if exists av_retired cascade;
create schema av_live; create schema av_shadow; create schema av_retired;
create table av_live.t (id int primary key, filler text) with (autovacuum_vacuum_cost_delay = 100, autovacuum_vacuum_cost_limit = 1, autovacuum_vacuum_threshold = 1, autovacuum_vacuum_scale_factor = 0);
insert into av_live.t select i, repeat('x', 500) from generate_series(1, 100000) i;
create table av_shadow.t (like av_live.t including all);
delete from av_live.t where id % 2 = 0;
SQL
running() { psql -c "select count(*) from pg_stat_activity where backend_type = 'autovacuum worker' and query like '%av_live.t%'"; }
for i in $(seq 1 60); do [ "$(running)" != 0 ] && break; sleep 1; done
echo "server $(psql -c 'show server_version'), deadlock_timeout $(psql -c 'show deadlock_timeout'), autovacuum of the live table running: $(running)"

attempt() {
  local s; s=$(python3 -c 'import time; print(time.time())')
  local out; out=$(psql -v ON_ERROR_STOP=1 2>&1 <<SQL || true
begin; $1
alter table av_live.t set schema av_retired; alter table av_shadow.t set schema av_live; rollback;
SQL
)
  python3 -c "import time; print('%-88s %-10s %5.0f ms' % ('$2', 'failed' if 'ERROR' in '''$out''' else 'ok', (time.time() - $s) * 1000))"
}
for i in 1 2 3 4 5; do attempt "set local lock_timeout = '200ms';" "attempt $i, lock_timeout 200ms"; done
echo "autovacuum still running: $(running)"
attempt "set local lock_timeout = '3s';" "lock_timeout 3s, longer than deadlock_timeout"
for i in $(seq 1 60); do [ "$(running)" != 0 ] && break; sleep 1; done
echo "autovacuum running again: $(running)"
attempt "set local lock_timeout = '3s'; lock table av_live.t in share update exclusive mode; set local lock_timeout = '200ms';" "SHARE UPDATE EXCLUSIVE first with 3s, then the swap with 200ms"
psql -c "alter system reset autovacuum_naptime" -c "select pg_reload_conf()" -c "drop schema av_live cascade" -c "drop schema av_shadow cascade" -c "drop schema av_retired cascade" >/dev/null 2>&1
