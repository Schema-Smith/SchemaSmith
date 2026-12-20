# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# Sourced by the local sweeps: runs CI's own setup scripts (scripts/ci-*-setup.sh) the way CI's runner does, so the
# setup a local band gets is the setup a CI leg gets. Needs TEST_USER and TEST_PASSWORD.
#
# The runner's clients are ubuntu-latest's: MySQL 8.0 (built against OpenSSL 3) and PostgreSQL 16. A client inside
# the server container is not that client: MySQL 5.7's TLS 1.1 passed a grant there and failed CI's.
. "$(dirname "${BASH_SOURCE[0]}")/require-images.sh"
CI_MYSQL_CLIENT_IMAGE='mysql:8.0'
CI_PSQL_IMAGE='postgres:16'
export CI_PSQL_IMAGE

# Each setup names the login it creates; called by hand without it, say which variable is missing.
# It returns rather than using ${VAR:?}, which ends the whole calling shell: a sweep then stops without its summary.
ci_require_test_login() {
  [ -n "${TEST_USER:-}" ] || { echo "ci-steps-local.sh: set TEST_USER (the test login, TestUser in the sweeps) before calling a ci_*_setup function" >&2; return 1; }
  [ -n "${TEST_PASSWORD:-}" ] || { echo "ci-steps-local.sh: set TEST_PASSWORD before calling a ci_*_setup function" >&2; return 1; }
}

# <docker network: "bridge" or "container:<name>"> <host> <port> <image>:<tag> [lctn1]
# On the bridge the server is reached at its published port on host.docker.internal; inside a server's network
# namespace it is 127.0.0.1:3306.
ci_mysql_family_setup() {
  ci_require_test_login || return 1
  local net=$1; shift
  local scripts
  scripts=$(cd scripts && (pwd -W 2>/dev/null || pwd))
  local hostmap=()
  [ "$net" = bridge ] && hostmap=(--add-host host.docker.internal:host-gateway)
  ss_require_images "$CI_MYSQL_CLIENT_IMAGE" || return 1
  MSYS_NO_PATHCONV=1 docker run --pull never --rm --network "$net" "${hostmap[@]}" \
    -e TEST_USER="$TEST_USER" -e TEST_PASSWORD="$TEST_PASSWORD" -v "$scripts:/ci:ro" \
    "$CI_MYSQL_CLIENT_IMAGE" bash /ci/ci-mysql-family-setup.sh "$@"
}

# <container> <published port>
ci_postgres_setup() {
  ci_require_test_login || return 1
  TEST_USER="$TEST_USER" TEST_PASSWORD="$TEST_PASSWORD" bash scripts/ci-postgres-setup.sh "$1" host.docker.internal "$2"
}

# <container> <sa password>
ci_sqlserver_setup() {
  ci_require_test_login || return 1
  bash scripts/ci-sqlserver-setup.sh "$1" "$2" "$TEST_USER"
}
