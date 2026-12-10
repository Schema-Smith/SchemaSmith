#!/usr/bin/env bash
# Let go of the lock ./hold-lock.sh holds on Orders in online_m7: ends the holding session, which rolls its
# transaction back. Returns once the lock is gone. Safe to run when nothing is held.
#   ./release-lock.sh <sqlserver|postgres|mysql|mariadb>
set -u
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
engine="${1:-}"
case "$engine" in
  sqlserver)
    admin=master
    end="DECLARE @s int = (SELECT TOP 1 session_id FROM sys.dm_exec_requests WHERE wait_type = 'WAITFOR' AND database_id = DB_ID('online_m7')); DECLARE @k nvarchar(30) = N'KILL ' + CAST(@s AS nvarchar(10)); IF @s IS NOT NULL EXEC (@k)"
    held="SELECT COUNT(*) FROM sys.dm_exec_requests WHERE wait_type = 'WAITFOR' AND database_id = DB_ID('online_m7')" ;;
  postgres)
    admin=postgres
    end="SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = 'online_m7' AND pid <> pg_backend_pid() AND query LIKE '%pg_sleep(%'"
    held="SELECT count(*) FROM pg_stat_activity WHERE datname = 'online_m7' AND pid <> pg_backend_pid() AND query LIKE '%pg_sleep(%'" ;;
  mysql|mariadb)
    admin=mysql
    end="SELECT IFNULL(CONCAT('KILL ', MIN(ID)), 'DO 0') INTO @k FROM information_schema.PROCESSLIST WHERE DB = 'online_m7' AND INFO LIKE 'DO SLEEP(%'; PREPARE s FROM @k; EXECUTE s; DEALLOCATE PREPARE s;"
    held="SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE DB = 'online_m7' AND INFO LIKE 'DO SLEEP(%'" ;;
  *) echo "usage: $0 <sqlserver|postgres|mysql|mariadb>" >&2; exit 2 ;;
esac
count() {
  local n; n="$("$HERE/../lab-sql.sh" "$engine" "$admin" "$held" 2>/dev/null | tr -d '[:space:]')"
  case "$n" in ''|*[!0-9]*) echo "Can't reach $engine to look for the lock; is the sandbox up?" >&2; exit 1 ;; esac
  echo "$n"
}
ended=no
for _ in $(seq 1 30); do
  n=$(count) || exit 1
  [ "$n" = 0 ] && {
    if [ "$ended" = yes ]; then echo "Released the lock on Orders in online_m7 ($engine)."
    else echo "No lock held on Orders in online_m7 ($engine)."; fi
    exit 0; }
  "$HERE/../lab-sql.sh" "$engine" "$admin" "$end" > /dev/null 2>&1
  ended=yes
  sleep 1
done
echo "The lock on Orders in online_m7 ($engine) is still held after 30 seconds." >&2; exit 1
