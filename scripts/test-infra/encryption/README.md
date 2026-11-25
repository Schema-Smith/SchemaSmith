# Encryption test infrastructure (LOCAL-ONLY)

At-rest table encryption (`ENCRYPTED=YES` on MariaDB, `ENCRYPTION='Y'` on MySQL) needs a server-side
key-management backend that the stock demo/CI containers do not have, and GitHub Actions `services:`
cannot mount the required plugin config. So encryption integration tests run locally via
`scripts/run-encryption-sweep.sh`, the same pattern as the genuine-binary sweep, not in CI.

- **`mariadb/`** — WORKING. `file_key_management` plugin + a fixed TEST key. `run-encryption-sweep.sh`
  builds this image and runs the `Encryption` MariaDB tests against it.
- **MySQL** — WORKS with the older `keyring_file` plugin, loaded early, on the stock `mysql:8.0` image (8.4
  removed the plugin):

  ```bash
  MSYS_NO_PATHCONV=1 docker run -d --name mysql-enc --memory 2g --memory-swap 2g -p 13499:3306 \
    -e MYSQL_ROOT_PASSWORD=... -e MYSQL_ROOT_HOST=% mysql:8.0 \
    --early-plugin-load=keyring_file.so --keyring_file_data=/var/lib/mysql-keyring/keyring
  ```

  `MSYS_NO_PATHCONV=1` matters from Git Bash: without it the `--keyring_file_data` path reaches Docker
  rewritten to a Windows path, the plugin fails to initialize, and every `ENCRYPTION='Y'` is refused with
  "Can't find master key from keyring". Check `information_schema.PLUGINS` shows `keyring_file` `ACTIVE`, point
  the `MySQL` test settings at the container (`SmithySettings_MySQL__Port` and friends) and run
  `Schema.IntegrationTests.MySQL.EncryptionQuenchTests` by name; it is `[Explicit]` because no CI container has a
  keyring. `mysql/` holds an earlier attempt with `component_keyring_file`, which stayed `Disabled` inside the
  image's entrypoint.

The keys here are TEST-ONLY fixtures (like the TestUser password), not secrets.
