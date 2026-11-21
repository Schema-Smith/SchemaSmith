#!/usr/bin/env bash
# Hold a lock in locks_m9 for <seconds>, from a session of its own, the way a long report or a forgotten open
# transaction would: a row lock on Orders (order 1), or with `status`, on OrderStatus (the 'open' row). With `stamp`, it locks
# SchemaSmith's own KindleStamp table outright, which is what holds up a drift check that kindles. Returns once the
# lock is taken; the session lets go when the time is up.
#   ./hold-lock.sh <sqlserver|postgres|mysql|mariadb> <seconds> [status|stamp]
set -u
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
engine="$1"; secs="$2"; which="${3:-orders}"
wait_ss="WAITFOR DELAY '00:$(printf '%02d:%02d' $((secs / 60)) $((secs % 60)))'"
case "$engine:$which" in
  sqlserver:orders)  sql="BEGIN TRAN; UPDATE dbo.Orders SET Amount = Amount WHERE OrderId = 1; $wait_ss; COMMIT" ;;
  sqlserver:status)  sql="BEGIN TRAN; UPDATE dbo.OrderStatus SET Label = Label WHERE Code = 'open'; $wait_ss; COMMIT" ;;
  sqlserver:stamp)   sql="BEGIN TRAN; SELECT TOP 1 1 FROM SchemaSmith.KindleStamp WITH (TABLOCKX, HOLDLOCK); $wait_ss; COMMIT" ;;
  postgres:orders)   sql="BEGIN; UPDATE public.orders SET amount = amount WHERE order_id = 1; SELECT pg_sleep($secs); COMMIT;" ;;
  postgres:status)   sql="BEGIN; UPDATE public.orderstatus SET label = label WHERE code = 'open'; SELECT pg_sleep($secs); COMMIT;" ;;
  postgres:stamp)    sql="BEGIN; LOCK TABLE \"SchemaSmith\".\"KindleStamp\" IN ACCESS EXCLUSIVE MODE; SELECT pg_sleep($secs); COMMIT;" ;;
  mysql:orders|mariadb:orders) sql="START TRANSACTION; UPDATE Orders SET Amount = Amount WHERE OrderId = 1; DO SLEEP($secs); COMMIT;" ;;
  mysql:status|mariadb:status) sql="START TRANSACTION; UPDATE OrderStatus SET Label = Label WHERE Code = 'open'; DO SLEEP($secs); COMMIT;" ;;
  mysql:stamp|mariadb:stamp) sql="LOCK TABLES SchemaSmith_KindleStamp WRITE; DO SLEEP($secs); UNLOCK TABLES;" ;;
  *) echo "usage: $0 <sqlserver|postgres|mysql|mariadb> <seconds> [status|stamp]" >&2; exit 2 ;;
esac
"$HERE/../lab-sql.sh" "$engine" locks_m9 "$sql" > /dev/null 2>&1 &
sleep 3
case "$which" in status) table=OrderStatus ;; stamp) table="SchemaSmith's KindleStamp" ;; *) table=Orders ;; esac
echo "Holding a lock on $table in locks_m9 ($engine) for $secs seconds."
