#!/usr/bin/env bash
# Hold a row lock on Orders in online_m7 from a session of its own, the way a long report or a forgotten open
# transaction would, until ./release-lock.sh lets it go (or <max-seconds> pass, 600 by default). Returns once the
# server shows the lock held, however long that takes, so the deploy after it always meets the lock.
#   ./hold-lock.sh <sqlserver|postgres|mysql|mariadb> [max-seconds]
set -u
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
engine="${1:-}"; secs="${2:-600}"
case "$engine" in
  sqlserver)
    admin=master
    delay=$(printf '%02d:%02d:%02d' $((secs / 3600)) $((secs % 3600 / 60)) $((secs % 60)))
    sql="BEGIN TRAN; UPDATE dbo.Orders SET Amount = Amount WHERE OrderId = 1; WAITFOR DELAY '$delay'; COMMIT"
    held="SELECT COUNT(*) FROM sys.dm_exec_requests WHERE wait_type = 'WAITFOR' AND database_id = DB_ID('online_m7')" ;;
  postgres)
    admin=postgres
    sql="BEGIN; UPDATE public.orders SET amount = amount WHERE order_id = 1; SELECT pg_sleep($secs); COMMIT;"
    held="SELECT count(*) FROM pg_stat_activity a WHERE a.datname = 'online_m7' AND a.pid <> pg_backend_pid() AND a.query LIKE '%pg_sleep(%' AND EXISTS (SELECT 1 FROM pg_locks l WHERE l.pid = a.pid AND l.locktype = 'transactionid')" ;;
  mysql|mariadb)
    admin=mysql
    sql="START TRANSACTION; UPDATE Orders SET Amount = Amount WHERE OrderId = 1; DO SLEEP($secs); COMMIT;"
    held="SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE DB = 'online_m7' AND INFO LIKE 'DO SLEEP(%'" ;;
  *) echo "usage: $0 <sqlserver|postgres|mysql|mariadb> [max-seconds]" >&2; exit 2 ;;
esac
count() {
  local n; n="$("$HERE/../lab-sql.sh" "$engine" "$admin" "$held" 2>/dev/null | tr -d '[:space:]')"
  case "$n" in ''|*[!0-9]*) echo "Can't reach $engine to look for the lock; is the sandbox up?" >&2; exit 1 ;; esac
  echo "$n"
}
exists="SELECT COUNT(*) FROM sys.databases WHERE name = 'online_m7'"
[ "$engine" = postgres ] && exists="SELECT count(*) FROM pg_database WHERE datname = 'online_m7'"
case "$engine" in mysql|mariadb) exists="SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = 'online_m7'" ;; esac
if [ "$("$HERE/../lab-sql.sh" "$engine" "$admin" "$exists" 2>/dev/null | tr -d '[:space:]')" != 1 ]; then
  echo "online_m7 isn't on $engine yet; run the module's first deploy before holding a lock." >&2; exit 1
fi
n=$(count) || exit 1
if [ "$n" != 0 ]; then
  echo "A lock on Orders in online_m7 ($engine) is already held. ./release-lock.sh $engine lets it go."; exit 0
fi
"$HERE/../lab-sql.sh" "$engine" online_m7 "$sql" > /dev/null 2>&1 &
for _ in $(seq 1 120); do
  n=$(count) || exit 1
  [ "$n" = 1 ] && {
    echo "Holding a lock on Orders in online_m7 ($engine) until ./release-lock.sh $engine (at most $secs seconds)."; exit 0; }
  sleep 1
done
echo "The lock on Orders in online_m7 ($engine) was not taken within 2 minutes; is the sandbox up?" >&2; exit 1
