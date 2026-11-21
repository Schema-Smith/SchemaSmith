#!/usr/bin/env bash
# Run pt-online-schema-change against the sandbox's MySQL (online_m7.Orders) from the Percona Toolkit image, on the
# sandbox's own Docker network, so nothing needs installing.
#   ./ptosc.sh "<alter clause>"        e.g. ./ptosc.sh 'MODIFY COLUMN `Amount` DECIMAL(12,2) NOT NULL'
set -u
alter="${1:?usage: $0 \"<alter clause>\"}"
net="$(docker inspect learn-mysql --format '{{range $k, $v := .NetworkSettings.Networks}}{{$k}}{{end}}')" || {
  echo "ptosc.sh: the sandbox's learn-mysql container isn't running; start the sandbox first." >&2; exit 1; }
docker run --rm --network "$net" percona/percona-toolkit:3.7.0 pt-online-schema-change \
  --alter "$alter" --execute "h=learn-mysql,u=root,p=Learn!Passw0rd,D=online_m7,t=Orders"
