#!/usr/bin/env bash
# Canary scan for the transient-input lab (vnext#1237). Run AFTER TransientInputLabTests against a local stack.
#
#   core/Workflows/transient-input-lab/scan-transient-canaries.sh [logs-dir]
#
# Every value the suite sends as transientInput starts with TI-SECRET-; every value it expects to be stored starts with
# TI-VISIBLE- (the positive control: a scan that cannot find TI-VISIBLE- proves nothing). The scan prints one line per
# sink and exits 1 when any sink holds a TI-SECRET- value, the database positive control finds nothing, a table could not
# be read, or a sink returned no data at all (an empty Redis dump, no log files, no OpenObserve rows). A sink that cannot
# be reached fails the run unless it is waived explicitly: SKIP_LOGS=1, SKIP_OO=1. Values stored in binary or encoded
# columns (bytea, base64) are outside a text scan; the runtime stores none of the lab's values that way.
#
# Sinks: every table of the workflow database (each row as text: all flow schemas, sys_queues, the outbox and
# InstanceJobs included), every Redis key (strings, hashes, lists, sets, sorted sets, streams), the host log files of
# `run-docker.sh up core`, and OpenObserve (stream vnext, logs and traces) when it answers on :5080.
#
# Environment: PG_CONTAINER (vnext-postgres), PG_DB (Aether_WorkflowDb), REDIS_CONTAINER (vnext-redis),
# OO_URL (http://localhost:5080), OO_AUTH (user:password for OpenObserve; the scan is skipped without it),
# OO_WINDOW_MINUTES (120), OO_MAX_ROWS (200000 per logs/traces; reaching it fails the run as a partial scan).
set -uo pipefail

SECRET="TI-SECRET-"
VISIBLE="TI-VISIBLE-"
PG_CONTAINER="${PG_CONTAINER:-vnext-postgres}"
PG_DB="${PG_DB:-Aether_WorkflowDb}"
REDIS_CONTAINER="${REDIS_CONTAINER:-vnext-redis}"
LOGS="${1:-$(cd "$(dirname "$0")/../../../.." && pwd)/vnext/.vnext-local/domains/core/logs}"
OO_URL="${OO_URL:-http://localhost:5080}"
failed=0

report() {  # sink secretHits visibleHits
  printf '%-34s secret=%-6s visible=%s\n' "$1" "$2" "$3"
  [ "$2" = "0" ] || failed=1
}

# ── database ─────────────────────────────────────────────────────────────────
# Every row of every table in every schema, as text (`row::text` covers every column, jsonb included). One psql session
# runs one query per table through \gexec in autocommit, so no transaction holds a lock per table (a single pg_dump of a
# database with this many flow schemas runs out of lock slots; one pg_dump per schema takes hours).
db_errors_file="$(mktemp)"
db_rows="$(docker exec -i "$PG_CONTAINER" psql -U postgres -d "$PG_DB" -tA -F '|' 2>"$db_errors_file" <<SQL
SELECT format('SELECT %L, count(*) FILTER (WHERE x::text LIKE %L), count(*) FILTER (WHERE x::text LIKE %L) FROM %I.%I x',
              schemaname || '.' || tablename, '%${SECRET}%', '%${VISIBLE}%', schemaname, tablename)
FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')
\gexec
SQL
)"
if [ -z "$db_rows" ]; then
  echo "database: no rows scanned (container $PG_CONTAINER, db $PG_DB)"; failed=1
else
  tables="$(printf '%s\n' "$db_rows" | grep -c '|')"
  expected="$(docker exec "$PG_CONTAINER" psql -U postgres -d "$PG_DB" -tAc \
    "select count(*) from pg_tables where schemaname not in ('pg_catalog', 'information_schema')")"
  db_errors="$(grep -c 'ERROR' "$db_errors_file" || true)"
  if [ "$tables" != "$expected" ] || [ "$db_errors" != "0" ]; then
    echo "database: scanned $tables of $expected tables, $db_errors query error(s)"; head -5 "$db_errors_file"; failed=1
  fi
  db_secret="$(printf '%s\n' "$db_rows" | awk -F'|' '{s+=$2} END {print s+0}')"
  db_visible="$(printf '%s\n' "$db_rows" | awk -F'|' '{s+=$3} END {print s+0}')"
  report "database ($tables tables)" "$db_secret" "$db_visible"
  [ "$db_visible" != "0" ] || { echo "  positive control failed: no $VISIBLE value in the database"; failed=1; }
  [ "$db_secret" = "0" ] || printf '%s\n' "$db_rows" | awk -F'|' '$2 > 0'
  printf '%s\n' "$db_rows" | awk -F'|' '$3 > 0 {print "  positive control in " $1 ": " $3 " row(s)"}' | head -10
fi
rm -f "$db_errors_file"

# ── redis ────────────────────────────────────────────────────────────────────
redis_dump="$(docker exec "$REDIS_CONTAINER" sh -c '
  redis-cli --scan --pattern "*" | while IFS= read -r k; do
    t=$(redis-cli type "$k")
    case "$t" in
      string) redis-cli --raw get "$k" ;;
      hash)   redis-cli --raw hgetall "$k" ;;
      list)   redis-cli --raw lrange "$k" 0 -1 ;;
      set)    redis-cli --raw smembers "$k" ;;
      zset)   redis-cli --raw zrange "$k" 0 -1 ;;
      stream) redis-cli --raw xrange "$k" - + ;;
    esac
    printf "%s\n" "$k"
  done' 2>/dev/null)"
if [ -z "$redis_dump" ]; then
  echo "redis: no key read (container $REDIS_CONTAINER) — the scan cannot vouch for it"; failed=1
fi
report "redis (every key and value)" \
  "$(printf '%s' "$redis_dump" | grep -o "$SECRET" | wc -l | tr -d ' ')" \
  "$(printf '%s' "$redis_dump" | grep -o "$VISIBLE" | wc -l | tr -d ' ')"

# ── host logs ────────────────────────────────────────────────────────────────
if [ -d "$LOGS" ] && ls "$LOGS"/*.log >/dev/null 2>&1; then
  logs_secret="$(cat "$LOGS"/*.log 2>/dev/null | grep -o "$SECRET" | wc -l | tr -d ' ')"
  logs_withheld="$(cat "$LOGS"/*.log 2>/dev/null | grep -o "withheld: transient input hop" | wc -l | tr -d ' ')"
  report "host logs ($LOGS)" "$logs_secret" "n/a (withheld lines: $logs_withheld)"
  [ "$logs_secret" = "0" ] || grep -n "$SECRET" "$LOGS"/*.log | cut -c1-240 | head -20
elif [ "${SKIP_LOGS:-0}" = "1" ]; then
  echo "host logs: SKIPPED (SKIP_LOGS=1)"
else
  echo "host logs: no *.log in $LOGS — set SKIP_LOGS=1 to waive"; failed=1
fi

# ── OpenObserve (logs and traces) ────────────────────────────────────────────
# Pulls every row of stream `vnext` in the window (default: the last 2 hours) and greps it locally, so the scan does not
# depend on column names (body, attributes, span events, status messages are all in the row JSON).
if [ -n "${OO_AUTH:-}" ] && curl -fs -o /dev/null -u "$OO_AUTH" "$OO_URL/healthz"; then
  now=$(( $(date +%s) * 1000000 )); from=$(( now - ${OO_WINDOW_MINUTES:-120} * 60 * 1000000 ))
  for type in logs traces; do
    rows=""; offset=0; total=0; truncated=0
    while :; do
      page="$(curl -s -u "$OO_AUTH" -H 'content-type: application/json' "$OO_URL/api/default/_search?type=$type" \
        -d "{\"query\":{\"sql\":\"SELECT * FROM \\\"vnext\\\"\",\"start_time\":$from,\"end_time\":$now,\"from\":$offset,\"size\":5000}}")"
      count="$(printf '%s' "$page" | python3 -c 'import json,sys; print(len(json.load(sys.stdin).get("hits",[])))' 2>/dev/null || echo 0)"
      rows="$rows$page"; total=$((total + count)); offset=$((offset + 5000))
      [ "$count" -lt 5000 ] && break
      [ "$offset" -ge "${OO_MAX_ROWS:-200000}" ] && { truncated=1; break; }
    done
    [ "$total" -gt 0 ] || { echo "openobserve $type: 0 rows in the window — nothing was scanned"; failed=1; }
    # A window larger than the row cap is scanned only in part: fail instead of reporting a partial scan as clean.
    [ "$truncated" = 0 ] || { echo "openobserve $type: stopped at ${OO_MAX_ROWS:-200000} rows, the window holds more — narrow OO_WINDOW_MINUTES or raise OO_MAX_ROWS"; failed=1; }
    report "openobserve $type ($total rows)" \
      "$(printf '%s' "$rows" | grep -o "$SECRET" | wc -l | tr -d ' ')" \
      "$(printf '%s' "$rows" | grep -o "$VISIBLE" | wc -l | tr -d ' ') (withheld: $(printf '%s' "$rows" | grep -o 'withheld: transient input hop' | wc -l | tr -d ' '))"
  done
elif [ "${SKIP_OO:-0}" = "1" ]; then
  echo "openobserve: SKIPPED (SKIP_OO=1) — spans not scanned"
else
  echo "openobserve: not reachable or OO_AUTH unset — set SKIP_OO=1 to waive"; failed=1
fi

[ "$failed" = 0 ] && echo "RESULT: no transient value found in any scanned sink" || echo "RESULT: FAILED"
exit "$failed"
