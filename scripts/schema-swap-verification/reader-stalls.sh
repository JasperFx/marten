#!/bin/bash
# marten#6519, question 8: how long readers stall while a table of a few million rows is swapped, with constant reads
# and a writer. Usage: reader-stalls.sh <container> [rows]
# Runs pgbench inside the PostgreSQL container, so no network is measured.
set -euo pipefail
container=$1; rows=${2:-3000000}
db=swap_stalls
psql() { docker exec -i "$container" psql -U postgres -d $db -X -q -v ON_ERROR_STOP=1 "$@"; }
docker exec -i "$container" psql -U postgres -Xqc "drop database if exists $db with (force)" -c "create database $db" 2>/dev/null
inside() { docker exec -i "$container" bash -c "$1"; }
target="-h 127.0.0.1 -p 5432"

echo "$(psql -Atc 'select version()' | cut -d, -f1), $rows rows"

psql <<SQL
set client_min_messages = error;
create schema live; create schema shadow; create schema retired;
create table live.mt_doc_big (id bigint not null, data jsonb not null, mt_last_modified timestamptz default now(), mt_version bigint not null default 0, name varchar, constraint pkey_mt_doc_big_id primary key (id));
insert into live.mt_doc_big (id, data, name) select i, jsonb_build_object('Id', i, 'Name', 'name ' || i, 'Filler', repeat('x', 200)), 'name ' || i from generate_series(1, $rows) i;
create index mt_doc_big_idx_name on live.mt_doc_big (name);
create table shadow.mt_doc_big (like live.mt_doc_big including defaults, constraint pkey_mt_doc_big_id primary key (id));
insert into shadow.mt_doc_big select * from live.mt_doc_big;
create index mt_doc_big_idx_name on shadow.mt_doc_big (name);
SQL
psql -c "vacuum analyze live.mt_doc_big" -c "vacuum analyze shadow.mt_doc_big" -c checkpoint

inside "cat > /tmp/read.sql <<'X'
\\set id random(1, $rows)
select id, data, mt_version from live.mt_doc_big where id = :id;
X
cat > /tmp/write.sql <<'X'
\\set id random(1, $rows)
insert into live.mt_doc_big (id, data, name) values (:id, '{\"w\": 1}', 'w') on conflict (id) do update set data = excluded.data, mt_version = live.mt_doc_big.mt_version + 1;
X"

# Runs swaps while pgbench reads and writes. \$1 name, \$2 lock_timeout, \$3 seconds, \$4 a long report's length or 0, \$5 pause between attempts
scenario() {
  local name=$1 timeout=$2 seconds=$3 report=$4 pause=$5
  inside "rm -f /tmp/r.* /tmp/w.*; export PGPASSWORD=postgres
    pgbench -n -M prepared -c 16 -j 4 -T $seconds -f /tmp/read.sql -l --log-prefix=/tmp/r $target -U postgres $db > /tmp/read.out 2>&1 &
    pgbench -n -M prepared -c 1 -T $seconds -f /tmp/write.sql -l --log-prefix=/tmp/w $target -U postgres $db > /tmp/write.out 2>&1 &
    sleep 3
    if [ $report != 0 ]; then psql -U postgres -d $db -Atqc 'select count(*) from (select pg_sleep($report) from live.mt_doc_big limit 1) t' >/dev/null & sleep 1; fi
    : > /tmp/attempts
    swaps=0; end=\$((SECONDS + $seconds - 6))
    while [ \$SECONDS -lt \$end ]; do
      s=\$(date +%s%N)
      if psql -U postgres -d $db -X -q -v ON_ERROR_STOP=1 -c \"begin; set local lock_timeout = '$timeout'; alter table live.mt_doc_big set schema retired; alter table shadow.mt_doc_big set schema live; alter table retired.mt_doc_big set schema shadow; commit\" >/dev/null 2>&1
      then echo ok \$(( (\$(date +%s%N) - s) / 1000 )) >> /tmp/attempts; sleep 1
      else echo timeout \$(( (\$(date +%s%N) - s) / 1000 )) >> /tmp/attempts; sleep $pause; fi
    done
    wait"
  echo "-- $name: lock_timeout $timeout, report ${report}s"
  inside "grep -c ok /tmp/attempts | sed 's/^/swaps done: /'; grep -c timeout /tmp/attempts | sed 's/^/attempts given up: /' || true
    grep ok /tmp/attempts | awk '{print \$2}' | sort -n | awk '{a[NR]=\$1} END {if (NR) printf \"swap, with psql start: median %.1f ms, max %.1f ms\n\", a[int((NR+1)/2)]/1000, a[NR]/1000}'
    for k in r w; do cat /tmp/\$k.* | awk '{print \$3}' | sort -n | awk -v k=\$k '{a[NR]=\$1} END {printf \"%s: %d statements, p50 %.2f, p99 %.2f, p99.9 %.2f, p99.99 %.2f, max %.1f ms; over 10 ms %d, over 50 ms %d, over 100 ms %d, over 1000 ms %d\n\", (k==\"r\"?\"reads\":\"writes\"), NR, a[int(NR*.5)]/1000, a[int(NR*.99)]/1000, a[int(NR*.999)]/1000, a[int(NR*.9999)]/1000, a[NR]/1000, c(a,NR,10000), c(a,NR,50000), c(a,NR,100000), c(a,NR,1000000)} function c(a,n,l, i) {for (i=n; i>0 && a[i]>l; i--); return n-i}'; done
    grep -hE 'failed|aborted|ERROR' /tmp/read.out /tmp/write.out | sort | uniq -c || true"
}

baseline() {
  inside "rm -f /tmp/r.* /tmp/w.*; export PGPASSWORD=postgres
    pgbench -n -M prepared -c 16 -j 4 -T 15 -f /tmp/read.sql -l --log-prefix=/tmp/r $target -U postgres $db > /tmp/read.out 2>&1 &
    pgbench -n -M prepared -c 1 -T 15 -f /tmp/write.sql -l --log-prefix=/tmp/w $target -U postgres $db > /tmp/write.out 2>&1 & wait"
  echo "-- no swap at all"
  inside "cat /tmp/r.* | awk '{print \$3}' | sort -n | awk '{a[NR]=\$1} END {printf \"reads: %d statements, p50 %.2f, p99 %.2f, p99.9 %.2f, p99.99 %.2f, max %.1f ms\n\", NR, a[int(NR*.5)]/1000, a[int(NR*.99)]/1000, a[int(NR*.999)]/1000, a[int(NR*.9999)]/1000, a[NR]/1000}'"
}

baseline
scenario "constant reads and one writer" 200ms 25 0 0.5
scenario "with a long report" 200ms 25 10 0.5
scenario "with a long report" 50ms 25 10 0.5
scenario "with a long report and no lock timeout" 0 25 10 0.5
docker exec -i "$container" psql -U postgres -Xqc "drop database $db with (force)"
