#!/usr/bin/env bash
# Return once the first deploy is inside its backfill (it has taken its deploy lock and is waiting at the gate),
# however long the server takes to get it there. Run from course3-module-08/<engine>, or name the engine.
#   ../wait-for-backfill.sh [sqlserver|postgres|mysql|mariadb]
set -u
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
engine="${1:-$(basename "$PWD")}"
case "$engine" in
  sqlserver) q="SELECT COUNT(*) FROM sys.dm_exec_requests WHERE wait_type = 'WAITFOR' AND database_id = DB_ID('orders_twodeploys')"; db=master ;;
  postgres)  q="SELECT count(*) FROM pg_stat_activity WHERE datname = 'orders_twodeploys' AND pid <> pg_backend_pid() AND query LIKE '%pg_sleep(%'"; db=postgres ;;
  mysql|mariadb) q="SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE DB = 'orders_twodeploys' AND (INFO LIKE '%backfill_wait_for_gate%' OR INFO LIKE 'DO SLEEP(%')"; db=information_schema ;;
  *) echo "usage: run from course3-module-08/<engine>, or $0 <sqlserver|postgres|mysql|mariadb>" >&2; exit 2 ;;
esac
for _ in $(seq 1 300); do
  n=$("$HERE/../lab-sql.sh" "$engine" "$db" "$q" 2>/dev/null | tr -d '[:space:]')
  [ -n "$n" ] && [ "$n" != 0 ] && { echo "The first deploy is in its backfill ($engine), waiting at the gate."; exit 0; }
  sleep 1
done
echo "The first deploy did not reach its backfill within 5 minutes ($engine); check first-deploy.log." >&2; exit 1
