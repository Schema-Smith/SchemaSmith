#!/usr/bin/env bash
# Paths below are repo-relative; this anchors the script so it runs from anywhere.
cd "$(dirname "$0")/.." || exit 1
# Encryption sweep (LOCAL-ONLY). At-rest table encryption needs a server-side key-management backend the
# stock demo/CI containers lack, and GitHub Actions `services:` cannot mount the plugin config -- so the
# `Encryption` tests run here, against throwaway servers that have one, the same way the genuine-binary
# sweep runs the pre-2016 SQL Server fixtures locally. See scripts/test-infra/encryption/README.md.
#
# MariaDB: file_key_management in a purpose-built image (scripts/test-infra/encryption/mariadb).
# MySQL: the keyring_file plugin, loaded early, on the stock mysql:8.0 image (8.4 removed the plugin). The
# MySQL encryption tests are [Explicit], because no CI container has a keyring, so they are named here.
set -u
# Git Bash would rewrite the keyring path into a Windows path, and the plugin would not start.
export MSYS_NO_PATHCONV=1

TEST_USER='TestUser'
TEST_PASSWORD='aCa2d805-41E5@40c4!98e7#92F93zzxo176'
PROJ='Schema/Schema.IntegrationTests/Schema.IntegrationTests.csproj'
KEEP=${KEEP_CONTAINERS:-0}
MARIADB_NAME='enc-mariadb-114'
MARIADB_PORT=13417
MYSQL_NAME='enc-mysql-80'
MYSQL_PORT=13418
FAILED=0

cleanup() {
  [ "$KEEP" = "1" ] && { echo "KEEP_CONTAINERS=1 -- leaving the encryption containers up"; return; }
  docker rm -fv "$MARIADB_NAME" "$MYSQL_NAME" >/dev/null 2>&1
}
trap cleanup EXIT

# wait_ready <name> <client-ping-command>
wait_ready() {
  echo -n "  waiting for $1"
  for _ in $(seq 1 90); do
    docker exec "$1" sh -c "$2" >/dev/null 2>&1 && { echo ""; return 0; }
    echo -n "."; sleep 2
  done
  echo ""; echo "  FAIL: $1 never became ready."; return 1
}

# run_tests <label> <filter> <env assignment>
run_tests() {
  local out rc summary total
  out=$(env "$3" dotnet test "$PROJ" -c Release --no-build --filter "$2" 2>&1)
  rc=$?
  summary=$(echo "$out" | grep -aE '^(Passed!|Failed!)' | tail -1)
  total=$(echo "$summary" | grep -oE 'Total:[[:space:]]*[0-9]+' | grep -oE '[0-9]+')
  # A fixture's one-time teardown error fails the run under a "Passed!" summary, and a zero-test run proves nothing.
  if [ "$rc" -eq 0 ] && echo "$summary" | grep -q '^Passed!' && [ "${total:-0}" != "0" ]; then
    echo "  $1: $summary"
  else
    FAILED=1
    echo "  $1: ${summary:-<no test summary emitted>}"
    echo "$out" | grep -aE '  Failed [A-Za-z]|Error occurred while kindling|No test (matches|is available)' | head -8 | sed 's/^/    /'
  fi
}

echo "===== Encryption sweep (MariaDB and MySQL, local-only) ====="
. scripts/require-images.sh
ss_require_images $(ss_dockerfile_bases scripts/test-infra/encryption/mariadb) mysql:8.0 || exit 1
echo "Building the MariaDB encryption image..."
if ! docker build -q -t schemasmith-enc-mariadb:11.4 scripts/test-infra/encryption/mariadb >/dev/null 2>&1; then
  echo "FAIL: could not build the MariaDB encryption image."; exit 1
fi

echo "Building Release once so the test legs run --no-build..."
if ! dotnet build SchemaSmith.sln -c Release -v q --nologo >/dev/null 2>&1; then
  echo "FAIL: Release build failed."; exit 1
fi

# ---- MariaDB ----
docker rm -fv "$MARIADB_NAME" >/dev/null 2>&1
docker run --pull never -d --name "$MARIADB_NAME" --memory 2g --memory-swap 2g \
  -e MARIADB_ROOT_PASSWORD="$TEST_PASSWORD" -e MARIADB_USER="$TEST_USER" \
  -e MARIADB_PASSWORD="$TEST_PASSWORD" -e MARIADB_DATABASE=TestMain \
  -p "$MARIADB_PORT:3306" schemasmith-enc-mariadb:11.4 >/dev/null
if wait_ready "$MARIADB_NAME" "mariadb-admin ping -h127.0.0.1 -uroot -p'$TEST_PASSWORD'"; then
  docker exec "$MARIADB_NAME" sh -c "mariadb -uroot -p'$TEST_PASSWORD' -e \"
    GRANT ALL PRIVILEGES ON *.* TO '$TEST_USER'@'%' WITH GRANT OPTION;
    FLUSH PRIVILEGES; SET GLOBAL max_connections = 2000;\"" >/dev/null 2>&1
  # Smoke-check the infra itself, or a green run would prove nothing.
  if docker exec "$MARIADB_NAME" sh -c "mariadb -uroot -p'$TEST_PASSWORD' -e \"
    CREATE DATABASE IF NOT EXISTS _encsmoke; CREATE TABLE _encsmoke.t (id INT) ENCRYPTED=YES; DROP DATABASE _encsmoke;\"" >/dev/null 2>&1; then
    echo "  MariaDB smoke check passed (ENCRYPTED=YES works)"
    run_tests MariaDB "TestCategory=Encryption&TestCategory=MariaDb" "SmithySettings_MariaDB__Port=$MARIADB_PORT"
  else
    FAILED=1; echo "  FAIL: the MariaDB image cannot create an ENCRYPTED table -- fix the infra before trusting the sweep."
  fi
else
  FAILED=1
fi
[ "$KEEP" = "1" ] || docker rm -fv "$MARIADB_NAME" >/dev/null 2>&1

# ---- MySQL ----
docker rm -fv "$MYSQL_NAME" >/dev/null 2>&1
docker run --pull never -d --name "$MYSQL_NAME" --memory 2g --memory-swap 2g \
  -e MYSQL_ROOT_PASSWORD="$TEST_PASSWORD" -e MYSQL_ROOT_HOST=% -e MYSQL_USER="$TEST_USER" \
  -e MYSQL_PASSWORD="$TEST_PASSWORD" -e MYSQL_DATABASE=TestMain \
  -p "$MYSQL_PORT:3306" mysql:8.0 \
  --early-plugin-load=keyring_file.so --keyring_file_data=/var/lib/mysql-keyring/keyring >/dev/null
# Over TCP, so the entrypoint's networkless first start does not count as ready.
if wait_ready "$MYSQL_NAME" "mysqladmin ping -h127.0.0.1 -uroot -p'$TEST_PASSWORD'"; then
  docker exec "$MYSQL_NAME" sh -c "mysql -h127.0.0.1 -uroot -p'$TEST_PASSWORD' -e \"
    GRANT ALL PRIVILEGES ON *.* TO '$TEST_USER'@'%' WITH GRANT OPTION;
    FLUSH PRIVILEGES; SET GLOBAL max_connections = 2000;\"" >/dev/null 2>&1
  if docker exec "$MYSQL_NAME" sh -c "mysql -h127.0.0.1 -uroot -p'$TEST_PASSWORD' -e \"
    CREATE DATABASE IF NOT EXISTS _encsmoke; CREATE TABLE _encsmoke.t (id INT) ENCRYPTION='Y'; DROP DATABASE _encsmoke;\"" >/dev/null 2>&1; then
    echo "  MySQL smoke check passed (ENCRYPTION='Y' works)"
    run_tests MySQL "FullyQualifiedName~Schema.IntegrationTests.MySQL.EncryptionQuenchTests" "SmithySettings_MySQL__Port=$MYSQL_PORT"
  else
    FAILED=1; echo "  FAIL: keyring_file did not start, so ENCRYPTION='Y' is refused -- fix the infra before trusting the sweep."
  fi
else
  FAILED=1
fi

echo ""
if [ "$FAILED" = "0" ]; then
  echo "PASS: MariaDB and MySQL encryption tests green."
else
  echo "FAIL: encryption sweep red (see above)."
fi
exit $FAILED
