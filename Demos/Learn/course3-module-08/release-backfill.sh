#!/usr/bin/env bash
# Open the backfill's gate (a row in BackfillGate), the way a real backfill would come to the end of its work, so the
# first deploy finishes. Run from course3-module-08/<engine>, or name the engine.
#   ../release-backfill.sh [sqlserver|postgres|mysql|mariadb]
set -u
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
engine="${1:-$(basename "$PWD")}"
case "$engine" in
  sqlserver) sql="INSERT INTO dbo.BackfillGate DEFAULT VALUES" ;;
  postgres)  sql="INSERT INTO public.backfillgate DEFAULT VALUES" ;;
  mysql|mariadb) sql="INSERT INTO BackfillGate () VALUES ()" ;;
  *) echo "usage: run from course3-module-08/<engine>, or $0 <sqlserver|postgres|mysql|mariadb>" >&2; exit 2 ;;
esac
"$HERE/../lab-sql.sh" "$engine" orders_twodeploys "$sql" > /dev/null && echo "The backfill's gate is open ($engine)."
