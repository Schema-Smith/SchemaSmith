#!/usr/bin/env bash
# Hold a row lock on Orders in online_m7 for <seconds>, from a session of its own, the way a long report or a
# forgotten open transaction would. Returns once the lock is taken; the session lets go when the time is up.
#   ./hold-lock.sh <sqlserver|postgres|mysql|mariadb> <seconds>
set -u
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
engine="$1"; secs="$2"
case "$engine" in
  sqlserver) sql="BEGIN TRAN; UPDATE dbo.Orders SET Amount = Amount WHERE OrderId = 1; WAITFOR DELAY '00:00:$(printf '%02d' "$secs")'; COMMIT" ;;
  postgres)  sql="BEGIN; UPDATE public.orders SET amount = amount WHERE order_id = 1; SELECT pg_sleep($secs); COMMIT;" ;;
  mysql|mariadb) sql="START TRANSACTION; UPDATE Orders SET Amount = Amount WHERE OrderId = 1; DO SLEEP($secs); COMMIT;" ;;
  *) echo "usage: $0 <sqlserver|postgres|mysql|mariadb> <seconds>" >&2; exit 2 ;;
esac
"$HERE/../lab-sql.sh" "$engine" online_m7 "$sql" > /dev/null 2>&1 &
sleep 3
echo "Holding a lock on Orders in online_m7 ($engine) for $secs seconds."
