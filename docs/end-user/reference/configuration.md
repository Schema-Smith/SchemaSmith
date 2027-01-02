# Configuration Reference

Applies to: SchemaQuench, SchemaTongs, DataTongs, SchemaShears — SQL Server, PostgreSQL, MySQL, and MariaDB. The sections from [DropSchemaBoundDependents](#dropschemabounddependents) on are SchemaQuench's deployment settings.

---

Every SchemaSmith CLI tool shares the same configuration spine -- one consistent system for settings files, environment variables, and command-line switches. Learn it once and it works the same way whether you're casting schemas, quenching databases, or extracting data, and whether your target is SQL Server, PostgreSQL, MySQL, or MariaDB. Tool-specific settings live on each tool's own reference page; this page covers the shared foundation.

The **platform** each operation runs against is not a CLI switch or an environment variable -- it's a property of the schema package itself. `Product.json` declares `Platform` (`SqlServer`, `PostgreSQL`, `MySQL`, or `MariaDb`), and the tools adapt their behavior accordingly. Each package is bound to its declared platform -- a `MariaDb` package deploys to MariaDB, not MySQL, and vice versa -- so the four package types are distinct even where MySQL and MariaDB share an engine family. One tool, four engines, same muscle memory.

> **MariaDB and MySQL.** MariaDB is a first-class platform with its own `Platform: MariaDb` package type, and it runs on SchemaSmith's MySQL engine. Wherever this documentation shows a MySQL example, idiom, or behavior, it applies to MariaDB as well — the two diverge only where explicitly called out (for example JSON handling, collation defaults, and the accepted `MinimumVersion` format). The packages themselves are **not** interchangeable: point a `MariaDb` package at a MariaDB target and a `MySQL` package at a MySQL target, never the reverse.

---

## CLI Switch Format

SchemaSmith is flexible about how you pass switches -- pick whichever style feels natural. All switches accept either a double-dash (`--`) or forward-slash (`/`) prefix. Separate the switch name from its value with `:` or `=`. A single leading dash (`-`) also works.

```
--switch:value
--switch=value
/switch:value
-switch:value
```

Switch names are **case-insensitive** -- `--logpath`, `--LogPath`, and `--LOGPATH` all do the same thing.

**An argument the tool does not recognize stops the run before anything connects** -- a misspelled switch, or a value written with a space instead of `:` or `=` (`--LogPath ./logs`). The tool names the argument, exits `2`, and changes nothing. Settings keys are different: an unrecognized key in a settings file is reported as a warning (below), because a settings file may be shared across tool versions.

Values that contain spaces must be quoted:

```
--ConfigFile:"C:\configs\my config.json"
/LogPath:"C:\My Logs\SchemaSmith"
```

Flags that take no value (like `--version` or `--help`) are specified without a separator.

---

## Common Switches

Every SchemaSmith CLI tool recognizes these switches. They're processed before any configuration is loaded.

| Switch | Aliases | Description |
|---|---|---|
| `--version` | `-v`, `--ver` | Print the tool name and version number, then exit. |
| `--help` | `-h`, `-?` | Print the available command-line switches, then exit. |
| `--ConfigFile:<path>` | | Path to the settings file. Overrides the default `<ToolName>.settings.json`; its values are still overridden by `SmithySettings_` environment variables and `--Key=value` switches. |
| `--LogPath:<path>` | | Directory for log files and backup subdirectories. Defaults to the tool's executable directory. SchemaTongs' cleanup scripts (`_OrphanCleanup_<Folder>.sql`, `_InvalidObjectCleanup.sql`) do not move with it: they stay in the template's `Logs` folder in the package. |
| `--ConnectionString:<connstr>` | | Full ADO.NET / Npgsql / MySqlConnector connection string appropriate to the target platform. When provided, this bypasses all individual connection settings (`Server`, `Port`, `User`, `Password`, `ConnectionProperties`). SchemaQuench, SchemaTongs, and DataTongs. |
| `--Encrypt` / `--NoEncrypt` | | Force transport encryption on or off using the right property per engine (SQL Server `Encrypt`, PostgreSQL `SSL Mode`, MySQL/MariaDB `SslMode`). Wins over `ConnectionProperties`. Applies to SchemaQuench, SchemaTongs, and DataTongs. |
| `--ExitNonZeroOnWarning` | | Exit `1` instead of `0` when the run finished but logged a warning, for pipelines that treat warnings as failures. Never lowers or replaces a failure code. `--ExitNonZeroOnWarning:false` turns it off, and the switch wins over the setting. Also available as the `ExitNonZeroOnWarning` setting. All four tools. |
| `--<Key>=<value>` | | Override any configuration option -- see [Overriding any setting](#overriding-any-setting). All four tools. |

### Tool-specific switches

Each tool adds its own switches on top of the common set. They are listed here so one page answers "what can I pass?"; the linked reference sections carry the detail.

**SchemaQuench** ([reference](schemaquench.md))

| Switch | Description |
|---|---|
| `--Validate` | Statically validate the schema package without connecting, then exit. See [Validate](validate.md). |
| `--TestConnection` | Test every configured server connection and the minimum version, then exit. No deployment. See [Pre-Flight Diagnostics](schemaquench.md#pre-flight-diagnostics). |
| `--PreviewTargets` | Validate, then list the databases and schemas each template would target (read-only), then exit. See [Pre-Flight Diagnostics](schemaquench.md#pre-flight-diagnostics). |
| `--WhatIf` | Dry run: report what would change and change nothing of yours. The same as `WhatIfONLY: true` in settings (`--WhatIf:false` is the same as not passing the switch). See [WhatIf Mode](schemaquench.md#whatif-mode). |
| `--WhatIfDetail:<mode>` | WhatIf console verbosity: `concise`, `normal` (default) or `verbose`. Does not affect the WhatIf summary file. |

| `--Drift` | Read-only check: does each target still match its package? Exits `0` for no drift, `5` for drift, `2` when a target failed or could not be checked. Refused together with `--WhatIf`. See [Drift Checks](schemaquench.md#drift-checks). |
| `--DriftFailOn:<list>` | What `--Drift` counts: a comma list of actions (`create`, `modify`, `drop`) and object types. The default is `create,modify,drop`: every type but `migrations`. An unknown word stops the run, exit `2`. See [What counts as drift](schemaquench.md#what-counts-as-drift). |
| `--report:<basepath>` | Write the deployment summary to `<basepath>.json` and `<basepath>.md` instead of the log directory. See [Redirecting the report](deployment-summary-report.md#redirecting-the-report). |

| `--WriteSummarySchema:<path>` | Write the JSON Schema of this version's deployment summary (`Summary.json`) to `<path>`, then exit. Needs no settings file and connects to nothing. Exits `0`, or `2` when no path is given or the file cannot be written. See [Deployment Summary Report](deployment-summary-report.md). |
| `--ResumeQuench` | Resume from an existing checkpoint when one is present. See [Checkpoint and Resume](schemaquench.md#checkpoint-and-resume). |
| `--CheckpointDirectory:<path>` | Directory for checkpoint files. Also the `CheckpointDirectory` setting. |
| `--ForceReKindle` | Re-deploy SchemaSmith's helper procedures this run even when the in-database kindle stamp is current. Also the `ForceReKindle` setting. See [ForceReKindle](schemaquench.md#forcerekindle). |
| `--WriteDebugSql` | Write the resolved SQL of each step to `ArtifactPath`. Also the `WriteDebugSql` setting. See [Debug SQL files](#debug-sql-files). |
| `--SkipKindlingForge` | Skip kindling for this run: the same as `KindleTheForge: false`, so a drift check, or a preview or deploy that updates tables, first checks the helpers already there are this version's and stops the target (exit `2`, no object changed) when they are not. Also accepted as a bare word (`SkipKindlingForge`, no dashes). See [KindleTheForge](schemaquench.md#kindletheforge). |
| `--verbose` | Log more of what the run does: the same as `VerboseLogging: true`. |
| `--ExitZeroOnDowngrade` | Exit `0` instead of `1` when the run finished but downgraded a feature the target lacks; the summary still says `Incomplete` and lists each one. `--ExitZeroOnDowngrade:false` turns it off, and the switch wins over the setting. Also the `ExitZeroOnDowngrade` setting. See [Exit codes](#exit-codes). |

**SchemaTongs** ([reference](schematongs.md))

| Switch | Description |
|---|---|
| `--WriteSchemasOnly` | Regenerate the `.json-schemas` for an existing product from `Product:Path` without connecting to a database, then exit. |

**DataTongs** ([reference](datatongs.md))

| Switch | Description |
|---|---|
| `--ConfigureDataDelivery` | Write data delivery configuration into the table JSON files after extraction. Also `ShouldCast:ConfigureDataDelivery`. See [--ConfigureDataDelivery](datatongs.md#--configuredatadelivery). |
| `--TemplatePath:<path>` | The template root (containing `Tables/`) that `--ConfigureDataDelivery` writes into. Also the `TemplatePath` setting. |
| `--DeliveryEncoding:<encoding>` | Content-file encoding for extracted data: `Json` or `Xml`. Unset, it is `Json`, or `Xml` from a SQL Server source older than 2017, where `Json` is refused. Also `ShouldCast:DeliveryEncoding`. See [Delivery encoding](datatongs.md#delivery-encoding-xml-for-legacy-sql-server). |

**SchemaShears** ([reference](schemashears.md#cli-switches))

| Switch | Description |
|---|---|
| `--Source:<path>` | The full product folder to carve the patch from. Also the `SourcePath` setting. |
| `--Manifest:<path>` | The file listing the product-relative paths to include. Also `ManifestPath`. |
| `--AlwaysInclude:<path>` | Optional file listing paths and folders that are always included. Also `AlwaysIncludePath`. |
| `--Output:<path>` | Destination folder for the patch package. Also `OutputPath`. |
| `--Zip` | Also produce `<Output>.zip`. Also the `Zip` setting. |
| `--AllowDrops:<list>` | Comma-separated drop categories to leave enabled (for example `Columns,Indexes`); empty suppresses every drop. Also `AllowDrops`. See [Drop Suppression](schemashears.md#drop-suppression). |

### Examples

```bash
# Deploy a schema package with a custom config and log directory
SchemaQuench --ConfigFile:production.json --LogPath:C:\Logs

# Extract a schema using a specific config
SchemaTongs --ConfigFile:extract-config.json

# Export data merge scripts, overriding the connection entirely (SQL Server)
DataTongs --ConnectionString:"Data Source=myserver;Initial Catalog=mydb;User ID=sa;Password=secret;TrustServerCertificate=True;"

# Same thing, PostgreSQL
DataTongs --ConnectionString:"Host=myserver;Port=5432;Database=mydb;Username=deploy;Password=secret;"

# Same thing, MySQL
DataTongs --ConnectionString:"Server=myserver;Port=3306;Database=mydb;User=deploy;Password=secret;AllowUserVariables=true;"

# Check which version is installed
SchemaQuench --version

# See available switches
SchemaTongs --help
```

---

## Configuration Hierarchy

SchemaSmith layers configuration so you can set sensible defaults in a file and override just the pieces that change per environment. Later sources override earlier ones. The full chain, from lowest to highest priority:

1. **Settings file** -- `<ToolName>.settings.json`, or the file `--ConfigFile` names
2. **User secrets** -- .NET user secrets (debug builds only, not present in release builds)
3. **Environment variables** -- prefixed with `SmithySettings_`
4. **CLI switches** -- the named switches (`--ConnectionString`, `--LogPath`) plus the `--Key=value` override form described below

This means a value set in the settings file can be overridden by an environment variable, and a CLI switch always wins. `--ConfigFile` only chooses which file is the first layer, so a `SmithySettings_` variable set in the environment still overrides a value in the file it names; a tool that writes a settings file and then runs SchemaQuench with it should clear or set those variables itself.

### Override example

Suppose your `SchemaQuench.settings.json` sets the server:

```json
{
    "Target": {
        "Server": "dev-server"
    }
}
```

You can override just the server for a single run using an environment variable:

```bash
export SmithySettings_Target__Server=staging-server
SchemaQuench
```

Or override the entire connection from the command line:

```bash
SchemaQuench --ConnectionString:"Host=prod-server;Database=mydb;Username=deploy;Password=s3cret;"
```

The `--ConnectionString` switch bypasses all individual connection settings -- `Server`, `Port`, `User`, `Password`, and `ConnectionProperties` are all ignored when a full connection string is provided. SchemaQuench uses it for the primary server as given, and for each of the `SecondaryServers` with only the server changed, since a secondary shares the primary's credentials and port settings; the database is set per target in both cases.

### Overriding any setting

Beyond the named switches, **any** configuration option can be set or overridden from the command line with a `--Key=value` switch. This is the same override reach the `SmithySettings_` environment variables give you, without touching a file or exporting a variable -- ideal for CI and one-off runs.

The rule mirrors the environment-variable grammar exactly: an `=` separates the key from the value, and a double underscore (`__`) nests into the configuration hierarchy. Whatever you'd write after `SmithySettings_` you write after `--`:

| Command-line switch | Maps to config key | Environment-variable equivalent |
|---|---|---|
| `--MaxThreads=4` | `MaxThreads` | `SmithySettings_MaxThreads` |
| `--Target__Server=prod-db` | `Target:Server` | `SmithySettings_Target__Server` |
| `--Source__Password=s3cret` | `Source:Password` | `SmithySettings_Source__Password` |
| `--Target__ConnectionProperties__Encrypt=true` | `Target:ConnectionProperties:Encrypt` | `SmithySettings_Target__ConnectionProperties__Encrypt` |

```bash
# Override just the server and skip cert validation for a single run
SchemaQuench --Target__Server=staging-db --Target__ConnectionProperties__TrustServerCertificate=true
```

A `--Key=value` override sits at the top of the [configuration hierarchy](#configuration-hierarchy) -- it wins over the settings file, user secrets, and environment variables.

Three things to keep in mind:

- A key with no `:` in it takes `=` or `:` before its value: `--MaxThreads=4` and `--MaxThreads:4` are the same, and so are `--Target__Server=prod-db` and `--Target__Server:prod-db`. A key nested with `:` needs `=`: `--Target:Server=prod-db` sets `Target:Server`. Without an `=`, the first `:` ends the key, so `--Target:Server:prod-db` would give a value to the whole `Target` section. No tool reads that, so the run stops with exit code `2` before anything happens, and the message shows the form that works. `--Target=x` stops it too. The named switches (`--LogPath`, `--ConfigFile`, `--ConnectionString`) accept either separator.
- `--ConnectionString` still bypasses the individual connection settings. If you pass both `--ConnectionString` and a `--Source__Server=` / `--Target__Server=` override, the full connection string wins for connecting.
- Few overrides are range-checked for you. `MaxThreads`, for one, accepts `1` to `20`: a value outside that range, or one that is not a whole number, falls back to the default of `10`, with a warning in the progress log naming the value.

---

## Settings Files

Each tool looks for its own settings file by name:

| Tool | Default settings file |
|---|---|
| SchemaQuench | `SchemaQuench.settings.json` |
| SchemaTongs | `SchemaTongs.settings.json` |
| DataTongs | `DataTongs.settings.json` |
| SchemaShears | `SchemaShears.settings.json` |

The tool searches for the file in two locations, in order:

1. The **current working directory** (where you run the command)
2. The **tool's executable directory** (where the binary lives)

If the file is found in the current directory, that copy is used. If not, the tool falls back to the executable directory. If neither location has the file, the tool starts with an empty configuration (any required values must come from environment variables or CLI switches).

To use a different file entirely, pass the `--ConfigFile` switch:

```bash
SchemaQuench --ConfigFile:C:\configs\production.json
```

The path can be absolute or relative to the current working directory, `../shared/production.json` included. A file named this way must exist: the executable-directory fallback applies only to the default file name, and a `--ConfigFile` that is not found stops the run with exit code `2` before anything connects, naming the path it tried.

### Unrecognized settings are reported

A mistyped setting is otherwise invisible. `Target:Sever` binds nothing, so the run proceeds exactly as though you had never set it -- and a deployment that silently ignores half your configuration is worse than one that refuses to start.

Each tool therefore checks the settings it was given against the settings it actually reads, and warns about any key it does not recognize inside a section it reads (`Target:`, `Source:`, `ShouldCast:` and the like):

```
WARN  Configuration key 'Target:Sever' is not read by SchemaQuench and will have no effect. Check for a typo.
```

It covers every configuration source -- settings file, `SmithySettings_` environment variables, and `--Key=value` overrides on the command line all land in the same configuration and are all checked. A bare switch the tool does not recognize, such as `--NoSuchSwitch`, is stricter: it stops the run before anything happens (`Not recognized: … Nothing was run.`, exit code `2`). One with a value, such as `--NoSuchSwitch=1`, gets the warning above.

Four things are **not** reported:

- **Top-level keys.** A key outside any section, such as `MaxThreads` or `WhatIfONLY`, is not checked, so a misspelling of one (`MaxThread`) is silently ignored. Every SchemaShears setting is top-level, so none of them is checked. Spell these carefully.
- **Sections the tool does not own.** SchemaQuench says nothing about a `Source:` section. Both Tongs tools read `Target:` too (each connection key falls back to its `Target:` twin), so they do report a mistyped `Target:` key. A file may serve more than one tool, or carry settings for a version you have not installed yet.
- **Open sections**, where you choose the names: `ScriptTokens`, `Target:ConnectionProperties`, `Source:ConnectionProperties`, `Target:TemplateTargets`, `FolderMapping`, and `LogHygiene`. Anything beneath these is your value, not a setting name (`LogHygiene` checks its own four keys itself -- see [Tuning the scrubbing](#tuning-the-scrubbing)).
- **Array elements** such as `Target:Databases:0`.

It is a warning, not an error -- the run continues. Treat one as a typo until proven otherwise.

### The settings surface is enforced, not just documented

The set of settings each tool reads is data the tool checks itself against at startup, not a list maintained separately in prose. That is why an unrecognized key is reported rather than silently ignored: the reference above and the check the tool performs come from the same source, so they cannot drift apart.

---

## Environment Variables

Environment variables give you a clean way to inject configuration without touching files on disk -- exactly what you need in CI/CD pipelines and containers. SchemaQuench, SchemaTongs, and DataTongs read environment variables prefixed with `SmithySettings_`. The prefix is stripped, and double underscores (`__`) map to hierarchy separators in the configuration structure.

### Mapping rules

| Environment variable | Maps to config key | JSON equivalent |
|---|---|---|
| `SmithySettings_Target__Server` | `Target:Server` | `{ "Target": { "Server": "..." } }` |
| `SmithySettings_Target__Port` | `Target:Port` | `{ "Target": { "Port": "..." } }` |
| `SmithySettings_Target__User` | `Target:User` | `{ "Target": { "User": "..." } }` |
| `SmithySettings_Target__Password` | `Target:Password` | `{ "Target": { "Password": "..." } }` |
| `SmithySettings_Target__ConnectionProperties__TrustServerCertificate` | `Target:ConnectionProperties:TrustServerCertificate` | `{ "Target": { "ConnectionProperties": { "TrustServerCertificate": "..." } } }` |
| `SmithySettings_SchemaPackagePath` | `SchemaPackagePath` | `{ "SchemaPackagePath": "..." }` |
| `SmithySettings_WhatIfONLY` | `WhatIfONLY` | `{ "WhatIfONLY": "..." }` |

SchemaTongs and DataTongs use `Source` instead of `Target` for their connection section, so the equivalent variables start with `SmithySettings_Source__`:

```bash
# SchemaQuench connection
export SmithySettings_Target__Server=myserver
export SmithySettings_Target__Password=s3cret

# SchemaTongs / DataTongs connection
export SmithySettings_Source__Server=myserver
export SmithySettings_Source__Password=s3cret
```

Environment variables are especially useful in CI/CD pipelines and containers where you don't want secrets in files on disk.

---

## Connection Configuration

Each tool has one connection section. SchemaQuench uses a `Target` section (it writes to the server), while SchemaTongs and DataTongs use a `Source` section (they read from the server). The structure is the same either way, and the same keys work for every supported platform -- the adapter under the hood routes the call to the right client library based on the product's declared platform.

### Individual connection settings

```json
{
    "Target": {
        "Server": "myserver",
        "Port": "",
        "User": "deploy",
        "Password": "s3cret",
        "ConnectionProperties": {
            "TrustServerCertificate": "True"
        }
    }
}
```

| Key | Purpose |
|---|---|
| `Server` | Database server hostname or IP address. SchemaQuench deploys to `localhost` when `Target:Server` is absent. |
| `Port` | TCP port. Leave blank for the platform default (SQL Server `1433`, PostgreSQL `5432`, MySQL `3306`). |
| `User` | Login username. |
| `Password` | Login password. |
| `IntegratedSecurity` | SQL Server only. Set to `true` to force Windows Authentication, superseding any configured `User`/`Password`. |
| `Database` | Database name. Used by SchemaTongs and DataTongs. SchemaQuench reads its target databases from the schema package instead. |
| `ConnectionProperties` | Dictionary of additional connection string properties. Each key-value pair is appended to the built connection string. |
| `UnsupportedFeaturePolicy` | What to do when the package declares a feature the detected target version cannot support (e.g. `NULLS NOT DISTINCT` on PostgreSQL &lt; 15, Always Encrypted on SQL Server &lt; 2016, a CHECK constraint on MySQL &lt; 8.0.16). Applies on SQL Server, PostgreSQL, MySQL, and MariaDB. `warn` (default) emits the object without the unsupported aspect and records it under **Unsupported Feature Downgrades** in the deployment summary; `fail` aborts the run with a message naming the feature and the version it requires. Any other value stops the run with exit code `2` before any server is contacted. See [SchemaQuench — Version-adaptive code generation](engine-compatibility.md#version-adaptive-code-generation). |

**Windows authentication (SQL Server only):** Leave both `User` and `Password` blank, *or* set `IntegratedSecurity` to `true`. Either way the tool connects using the identity of the process. Prefer `IntegratedSecurity=true` when you are layering environment-variable or command-line overrides over a settings file that already carries a `User`/`Password`: an override can add or change a value but cannot *clear* one -- on Windows, setting an environment variable to empty deletes it, so the file's credential would otherwise remain in force. The key lives in whichever connection section the tool owns, per the section note above: `Target:IntegratedSecurity` for SchemaQuench, `Source:IntegratedSecurity` for SchemaTongs and DataTongs. It is settable from any shell (for example `SmithySettings_Target__IntegratedSecurity=true`, or `SmithySettings_Source__IntegratedSecurity=true` for the Tongs tools). PostgreSQL, MySQL, and MariaDB require explicit credentials.

**Platform-specific connection properties:**

- *SQL Server* — `TrustServerCertificate`, `Encrypt`, `ApplicationIntent`, etc.
- *PostgreSQL* — `SslMode`, `Pooling`, `Timeout`, etc. (Npgsql keys)
- *MySQL* — `SslMode`, `ConnectionTimeout`, `AllowPublicKeyRetrieval`, etc. (MySqlConnector keys)

Whatever you put in `ConnectionProperties` is appended to the connection string for that platform's client library. Consult the corresponding driver documentation for the exhaustive list.

**On PostgreSQL, a backslash in an ordinary string is a backslash.** SchemaQuench, SchemaTongs and DataTongs run every session with `standard_conforming_strings = on`, whatever the role, the database or the server sets, so a package means the same everywhere. That covers your own scripts: write `E'...'` where you mean an escape. The setting of the database itself is not changed. PostgreSQL 19 no longer accepts `off`, so there the tools send nothing. A login that cannot read `pg_file_settings` (by default only a superuser can) cannot see that the server's own value is `off`: a deploy that declares this setting in `ServerSettings.json` stops and says so, and SchemaTongs leaves it out of the server settings it captures. Grant the login `SELECT` on `pg_file_settings` and `EXECUTE` on `pg_show_all_file_settings()` in the database it first connects to.

**Every pooled connection is reset before it is reused.** A script can change its session (`SET foreign_key_checks = 0`, `SET session_replication_role = replica`, a user variable), and the next step of the deploy must not inherit that. `ConnectionReset=False` (MySQL, MariaDB) and `No Reset On Close=true` (PostgreSQL) would turn the reset off, so they are ignored, whether they come from `ConnectionProperties` or a full connection string, in SchemaQuench, SchemaTongs and DataTongs alike. The first connection of a run that sets one logs, for example:

```text
MySQL/MariaDB connection property 'ConnectionReset=False' was ignored: every connection is reset before reuse, so a deploy step never runs on the session state an earlier step's scripts left. Remove it from the connection properties or connection string.
```

(`PostgreSQL connection property 'No Reset On Close=true' was ignored: ...` on PostgreSQL.) SQL Server always resets a pooled session.

**Transport encryption.** SchemaSmith connects to SQL Server with `Encrypt=True` declared explicitly (matching the Microsoft.Data.SqlClient default) — connections are encrypted unless you opt out. PostgreSQL and MySQL/MariaDB follow their own driver defaults. On PostgreSQL the default encrypts when the server offers it, without checking its certificate, and otherwise connects without encryption. It also connects without encryption when the TLS negotiation fails, or when the server or a proxy answers the encryption request with an error, and nothing is logged. A login the server refuses over TLS, such as one with a wrong password, is tried again without TLS; for an account whose `pg_hba.conf` method is `password`, that attempt sends the password as readable text. Use `--Encrypt` to require encryption: it refuses any connection without it. On MySQL and MariaDB the default also encrypts when the server supports it and otherwise connects without encryption; use `--Encrypt` to require it. To change the posture for a run:

- **`--NoEncrypt`** turns encryption off; **`--Encrypt`** forces it on. The switch sets the correct property for the target engine (SQL Server `Encrypt`, PostgreSQL `SSL Mode`, MySQL/MariaDB `SslMode`) and wins over `ConnectionProperties`. Use `--NoEncrypt` for an older or hardened SQL Server instance that classic `sqlcmd` reaches unencrypted but whose TLS handshake the modern driver cannot complete.
- Or set it explicitly through `ConnectionProperties` (`Encrypt` for SQL Server, `SslMode`/`SSL Mode` for MySQL/PostgreSQL), or with the equivalent `--Target__ConnectionProperties__Encrypt=false` override.
- **Checking the server's certificate on MySQL and MariaDB:** set `SslMode` to `VerifyFull`, and `SslCa` to the certificate file of the authority that issued the server's certificate. Without `SslCa` the authority must be one the machine already trusts, so a certificate the server made for itself is refused. `Preferred` and `Required` encrypt without checking. `DeferCertificateValidation=True`, which works only without `SslCa`, accepts a certificate that no authority confirms and lets a MariaDB 11.4 or later server vouch for it during the login. Leave it off on a network you do not trust.

### Full connection string override

Instead of individual settings, you can provide a complete connection string for the target platform:

```bash
# SQL Server
SchemaQuench --ConnectionString:"Data Source=myserver;Initial Catalog=mydb;User ID=sa;Password=s3cret;TrustServerCertificate=True;"

# PostgreSQL
SchemaQuench --ConnectionString:"Host=myserver;Port=5432;Database=mydb;Username=deploy;Password=s3cret;"

# MySQL
SchemaQuench --ConnectionString:"Server=myserver;Port=3306;Database=mydb;User=deploy;Password=s3cret;AllowUserVariables=true;"
```

When `--ConnectionString` is provided, all individual connection settings (`Server`, `Port`, `User`, `Password`, `ConnectionProperties`) are bypassed.

On MySQL and MariaDB the string must include `AllowUserVariables=true`. SchemaSmith's procedures run prepared statements that use user variables, and the connection a tool builds from the individual settings always sets it. An override without it logs a warning in SchemaQuench, SchemaTongs and DataTongs.

---

## Sensitive value masking

Your credentials stay out of the logs. When a tool logs its active configuration at startup, its resolved command-line switches, and (for SchemaQuench) its product and template script tokens, it scrubs any value whose name matches a built-in sensitive-name set, so a log is safe to attach to a support ticket, paste into a CI artifact, or drop into a screenshot.

The default sensitive-name patterns (case-insensitive, substring match) are `Password`, `Pwd`, `Secret`, `ApiKey`, `Token`, `ConnectionString`, and `Credential`. A matched value renders as `***` while its name still prints, so you can confirm the setting exists without exposing it. An embedded `Password=` / `Pwd=` inside a connection-string value is stripped even when the surrounding setting or token is not sensitively named -- one leaked connection string is one too many.

**A credential inside a URL is masked too.** A value shaped like `scheme://user:secret@host/path` has its password replaced with `***`, again regardless of what the setting is called. This matters because a URL rarely lives under a sensitively-named setting -- it is a webhook, a custom endpoint, or a URL inside a map-typed token -- and the password sits in the middle of the value rather than after a `Password=` key, so the connection-string rule above never saw it. The username, host, port, and path are all preserved, so a scrubbed line is still diagnosable.

Everything else is logged as-is, so you can still audit the active configuration from the log. The two exceptions above are matched on the *shape* of the value rather than the name of the setting, so they apply even where you have not told SchemaSmith the value is sensitive.

Example log output:

```
Configuration:
    Server: myserver
    Port: 5432
    User: deploy
    Password: ***
    ConnectionProperties:
      SslMode: Prefer
```

### Tuning the scrubbing

An optional `LogHygiene` block in any tool's `*.settings.json` tunes the behavior. With no block present, the defaults above apply.

```jsonc
"LogHygiene": {
  // Set false to suppress the token-logging section entirely -- one notice
  // line, no token names and no values -- and mask the ScriptTokens values in
  // the configuration echo. For products with hundreds of tokens. Default: true
  // (tokens are logged, with sensitive values scrubbed).
  "LogTokens": true,

  // Scrub these exact token names too, beyond the default patterns.
  "ScrubTokens": [ "Handshake", "TenantSeed" ],

  // Scrub names matching these extra patterns (contains-match; the * is optional).
  "ScrubPatterns": [ "*Salt*", "*PrivateKey*" ],

  // Opt a false positive back out -- log this name verbatim even though it
  // matches a default pattern (e.g. a column literally named "Token").
  "AllowTokens": [ "PublicToken" ]
}
```

When a token name appears in both `AllowTokens` and a scrub rule, `AllowTokens` wins and the value is logged verbatim -- but an embedded connection-string password is still stripped.

The three lists must be lists, even with one entry (`"ScrubTokens": [ "DeployKey" ]`), and `LogTokens` must be `true` or `false`. A block the tools cannot read -- a single value where a list belongs, a key that is not one of these four, or another `LogTokens` value -- is reported as a warning naming the key, and that part of the block has no effect.

The entries of a list whose name is sensitive are masked as well: `"password": [ "..." ]` logs `***` for each entry. The `LogHygiene` block itself is the exception, although `ScrubTokens` and `LogTokens` contain `Token`: its lists and `LogTokens` print as written, so the log shows which names it was asked to scrub.

---

## Logging

Good logs are the difference between a quick diagnosis and a long night. SchemaSmith gives you detailed, automatic logging out of the box.

### Framework

All CLI tools use [Apache Log4Net](https://logging.apache.org/log4net/). Each tool ships with an embedded Log4Net configuration that is loaded automatically at startup -- there's nothing to configure.

### Log files

Each tool writes two log files per run:

| Tool | Progress log | Error log |
|---|---|---|
| SchemaQuench | `SchemaQuench - Progress.log` | `SchemaQuench - Errors.log` |
| SchemaTongs | `SchemaTongs - Progress.log` | `SchemaTongs - Errors.log` |
| DataTongs | `DataTongs - Progress.log` | `DataTongs - Errors.log` |
| SchemaShears | `SchemaShears - Progress.log` | `SchemaShears - Errors.log` |

The **progress log** receives all informational output: the startup banner, active configuration, per-object progress, and completion status. Everything written to the progress log also appears on the console in real time.

The **error log** receives only error-level entries (such as SQL execution errors) and does **not** echo to the console.

Both log files are overwritten at the start of each run. Previous runs are preserved through the backup rotation described below.

Two runs can share a log directory: two deployments started at once from one install, or two jobs on one CI agent. When
another run still has the usual files open, the second run writes its own instead, with its process id before `.log`
(`SchemaQuench - Progress.12345.log`), and its first progress line says so. Its deployment summary takes the same number
(`SchemaQuench - Summary.12345.json` and `.md`), and the `Deployment summary written:` line names it, so read the path from
there or set your own with `--report`. Its archive below holds only its own files, under the usual names. A later run removes
such logs once no run has them open, and such a summary after a day.

### Console output

The console is a live mirror of the progress log, not a separate channel. Watching the console while a quench runs lets you follow startup, per-object progress, and completion in real time without tailing a file. Log4Net colorizes the console stream by level -- informational entries in green, warnings in yellow, errors in red -- so trouble catches your eye the moment it appears. The colours go when the output is redirected (a CI agent, `docker logs`), so a warning line also starts with `WARNING: ` and an error line with `ERROR: `, on the console and in the progress log; every other line is unchanged. Search for those two words to find each line `--ExitNonZeroOnWarning` counts.

When a script fails, you see a short error summary on the console and in the progress log (red, so it's hard to miss): `Unable to quench '<path>': <engine error>`, along with a pointer to the resolved SQL -- `Resolved SQL written to:` with [`WriteDebugSql`](#writedebugsql) on, or a `Rerun with --WriteDebugSql` hint with it off. That's enough to know what failed and where to look. The SQL itself never goes to a log: with `WriteDebugSql` on it is in the [debug file](#debug-sql-files), and the error log gets one line per failed script naming the error and that file. The error log also carries, on every engine, the failures that stop a run before or outside a script -- a refused argument or setting, a connection that could not be opened or was lost, a database or schema discovery that failed, a validation or version check -- each with its full exception. On SQL Server it additionally receives every error the engine raises on the deploy connection with its line number (`at Line: N`), which the progress log does not carry. The engine-by-engine split is in [Where errors are logged](error-codes-and-reporting.md#where-errors-are-logged).

> **Tip:** CI agents that capture stdout get the progress stream for free. If your pipeline step only saves stdout, you still have a readable transcript of successes and error summaries; archive the error log separately to keep each failure's full exception and, on SQL Server, the engine's line-numbered errors.

**Output encoding.** In a terminal, the console output uses the terminal's own code page. When a program starts a tool on Windows without a console window and reads its output, as a CI agent, scheduler or service does, the output is UTF-8. So is output piped or redirected in Git Bash, which reads UTF-8; piped output in PowerShell and the Command Prompt keeps the code page they read. The log files are always UTF-8.

### Structured logs

Set `LogFormat` to `json` and every tool writes one JSON object per line, to the console and to its log files, so a log platform (Datadog, New Relic, Sumo Logic, Splunk) ingests a run with no parse rules. The default, `text`, is the format described above. The value is not case-sensitive; anything other than `text` or `json` logs a warning (`LogFormat '<value>' is not recognized (text or json); logging as text.`) and the run logs as text. The setting applies to all four tools, and like any setting it can come from the settings file, `SmithySettings_LogFormat`, or the command line:

```bash
SchemaQuench --LogFormat:json
```

```json
{"timestamp":"2026-11-09T14:03:22.123Z","level":"info","message":"Quenching tables","tool":"SchemaQuench","runId":"5d2c1a0e-7f3b-4a55-9a0c-1c2f6f0e8b11","logger":"progress","server":"sql01","database":"Billing_0042","schema":"tenant_0042","template":"Tenant"}
```

| Field | Present | Meaning |
| --- | --- | --- |
| `timestamp` | always | UTC, ISO 8601 with milliseconds. |
| `level` | always | `debug`, `info`, `warn` or `error`. |
| `message` | always | The line's text. A message several lines long is still one JSON line. The `[server].[database] [Schema: x]` prefix the text format starts a target's lines with is left out, because the fields below carry it. |
| `tool` | always | `SchemaQuench`, `SchemaTongs`, `DataTongs` or `SchemaShears`. |
| `runId` | always | The run's id. In SchemaQuench it is the deployment summary's `run.id`, so a summary and its log lines join on it. |
| `logger` | always | `progress`, `error` or `failure`: the log file the line belongs to. |
| `server`, `database`, `schema`, `template` | on a target's lines | The target the line is about. `schema` only for a schema template. |
| `error` | on an exception | Its type, message and stack trace. |

The files keep their names, so a collector already reading `SchemaQuench - Progress.log` keeps working when the format changes. Standard output carries nothing but these lines, in UTF-8; the few lines a tool prints outside its logs (a log backup that failed, `--WriteSchemasOnly`'s report) go to standard error. `--help`, `--version` and the first-run screen print as usual. The JSON lines say exactly what the text lines say, no more.

### Failure triage roll-up

When a run finishes with one or more failures, SchemaQuench writes a third log alongside the progress and error logs — `SchemaQuench - Failures.log` — a consolidated, phase-grouped summary of *which* targets failed, so a single failure among many parallel targets isn't buried in one interleaved stream. Each failure is recorded with its scope, the engine error, the resolved-SQL artifact path (or, with `WriteDebugSql` off, the hint to rerun with it), and a captured tail of the lines leading up to it; a loud `*** FAILED` banner also marks each failure live on the console. A clean run leaves the file empty: every run truncates it when it starts, so a non-empty `Failures.log` always belongs to the latest run. The full behavior is described in [Error Codes & Reporting](error-codes-and-reporting.md#failure-triage-roll-up).

`FailureContextLines` (a SchemaQuench setting, default `25`) controls how many lines of lead-up context each failure captures. Set it to `0` to disable context capture entirely — the roll-up still lists the failed scopes and their errors. Set it in the settings file (`"FailureContextLines": 25`), as an environment variable (`SmithySettings_FailureContextLines=40`), or on the command line (`--FailureContextLines=40`).

### Log file location

By default, logs are written to the tool's executable directory. Override this with `--LogPath`:

```bash
SchemaQuench --LogPath:C:\Logs
SchemaTongs --LogPath:/var/log/schemasmith
DataTongs --LogPath:D:\BuildLogs
```

### Startup configuration dump

Immediately after loading configuration, every tool logs the resolved command-line switches followed by its complete active configuration to the progress log. This includes the tool name and version number, every switch passed on the command line, and every configuration key and its value (with sensitive values masked). This makes it straightforward to verify both the effective command line and the settings that were in effect for any given run.

Sensitive switches are scrubbed the same way configuration values are -- a `--Target__Password=...` or `--ConnectionString=...` renders its value as `***` while the switch name still prints, honoring the same `LogHygiene` rules described in [Sensitive value masking](#sensitive-value-masking):

```
Command line:
  ConfigFile: production.json
  Target__Server: prod-db
  Target__Password: ***

Configuration:
    Server: prod-db
    Password: ***
```

This list is written before the package is read, so it cannot show a value the package changes. Once the templates are loaded, SchemaQuench names each setting for which `Product.json` or a `Template.json` gives another value, with the value used and where it comes from:

```
Settings the package changes:
  DropIndexesRemovedFromProduct: False, from Product.json (the settings have True)
  DropUnknownIndexes: True for template 'Main', from its Template.json (not in the settings, default False)
```

It covers the drop settings, `PruneObsoleteMigrationTracking` and the [rebuild policy](#rebuildpolicy). A value a single table sets for itself is not listed.

### Log backup rotation

When a tool finishes (whether successfully or after an error), it backs up its log files before the process exits:

1. Determines the log directory (`--LogPath` value, or the executable directory if not specified).
2. Creates a numbered subdirectory: `<ToolName>.0001`. If that directory already exists, it increments: `.0002`, `.0003`, and so on.
3. Copies this run's log files (`<ToolName> - *.log`) into the new subdirectory, never those of another run writing to the same directory at the same time. SchemaQuench's deployment summary (`SchemaQuench - Summary.json` and `SchemaQuench - Summary.md`) is copied with them, unless `--report` sent it elsewhere. A run that writes no summary, such as `--TestConnection`, archives none.

The base log files in the log directory are **not deleted** after backup. Each run overwrites the base files and writes a copy into a new numbered subdirectory. This preserves the history of every run while keeping the base files current with the latest.

Example after three SchemaQuench runs:

```
C:\Tools\
    SchemaQuench - Progress.log      (latest run)
    SchemaQuench - Errors.log        (latest run)
    SchemaQuench.0001\               (first run backup)
    SchemaQuench.0002\               (second run backup)
    SchemaQuench.0003\               (third run backup)
```

### Debug SQL files

When a step fails -- a user or migration script, a generated quench procedure, a product-level `Before`/`After` script, a validation script (`BaselineValidationScript`, `VersionStampScript`), or a data-delivery merge -- the log says which step and why. With `WriteDebugSql` on, SchemaQuench also writes the exact token-expanded SQL of each step to a re-runnable `.sql` file, and the failure line points at it:

```
Unable to quench 'Before/01-seed-config.sql': Invalid column name 'Region'.
    Resolved SQL written to: C:\deploy\SchemaQuench - Failed 01-seed-config prod-db.TargetDB.sql
```

With it off, nothing is written, and that line reads `Rerun with --WriteDebugSql to write the resolved SQL of this step to <ArtifactPath>.` The failure roll-up's `Debug SQL:` line says the same.

A failed script's file has every batch the engine received, separated by `GO`, with the last-attempted batch marked `-- >>> FAILING BATCH (#N) >>>` (a best-effort hint: usually, not always, the batch that caused the error). The generated steps are written as they run, one file each:

```
SchemaQuench - Quench Missing Tables And Columns prod-db.NorthwindClone.sql
SchemaQuench - Quench Modified Tables prod-db.NorthwindClone.sql
SchemaQuench - Quench Indexes prod-db.NorthwindClone.sql
SchemaQuench - Parse Table Json prod-db.NorthwindClone.sql
```

When two failures of one run would share a name, such as `Before/01.sql` and `After/01.sql`, the second file gets `~2` before its extension.

**The files hold the real values.** Every token is expanded, so you can open the file, connect to the target and reproduce the failure. They are for local debugging only: do not attach one to a support ticket or a CI artifact. Every file opens with two comment lines, one naming the product, server, database, schema and the run that wrote it, and one saying it holds real values.

**Only the current failure's files are kept.** When a run starts on a target, it deletes the files an earlier run wrote for the same product, server, database and schema. When it finishes cleanly, it deletes its own. It reads the owner from the file's first line, so it never deletes a file it did not write: your own files, an older version's, another product's or another database's are left alone, even in a shared folder.

#### `WriteDebugSql`

Boolean, default `false`. Also the `--WriteDebugSql` switch.

```json
{ "WriteDebugSql": true }
```

#### `ArtifactPath`

Directory where `WriteDebugSql` writes the files. Unset, it is the current directory, not `LogPath`.

```json
{ "ArtifactPath": "C:\\deploy\\debug" }
```

| Default | Behavior |
|---|---|
| *(not set)* | The current working directory (where SchemaQuench was launched). |
| A directory path | The specified directory. Relative paths are resolved from the current working directory. |

The directory is created if it does not exist. The files never go to the log directory, so archiving logs never picks them up; `--LogPath` controls the progress and error logs only.

#### `ScrubArtifacts`

Deprecated and ignored: a run that sets it logs a warning. It masked sensitive values inside the SQL, which either missed a value or left SQL that still ran and wrote the placeholder (`SET Email = '***'`). The debug files are never masked; share the progress log, which is.

### Engine notices

SchemaSmith surfaces the database engine's informational output -- notices, prints, and server-side status messages -- into the progress log so you can see what the engine is telling you. The wiring differs per platform because each driver exposes that stream differently:

- **SQL Server** -- `PRINT` output and severity-10-or-lower errors arrive through the `InfoMessage` event. By default SchemaSmith promotes only severity-above-10 errors and `RAISERROR ... WITH STATE 100` notifications to the progress log; set `VerboseLogging: true` to include every `PRINT` and informational message.
- **PostgreSQL** -- `RAISE NOTICE` and `RAISE WARNING` output arrives through the Npgsql `Notice` event. SchemaSmith's own routines' notices always land in the progress log; a notice raised by your own script or function lands there only with `VerboseLogging: true`, as `PRINT` does on SQL Server. SchemaSmith filters out the `"... does not exist, skipping"` and `"... already exists, skipping"` notices that `DROP ... IF EXISTS` and `CREATE ... IF NOT EXISTS` produce during normal runs, so your log stays readable.
- **MySQL and MariaDB** -- the MySQL connector doesn't fire info-message events for long-running stored procedures, so SchemaSmith uses a table-based status channel. A `SchemaSmith_StatusMessages` table in the target database (created automatically during kindling) holds per-session progress rows; the generated quench procedures `INSERT` into it as they work, and a background poller on a separate connection reads the new rows every 200ms and writes them to the progress log. `SessionId` is scoped to `CONNECTION_ID()` so concurrent runs don't cross-talk, and the monitor deletes its rows on shutdown. There's no `VerboseLogging` dial on MySQL or MariaDB -- what you see is whatever the procedures chose to publish.

`VerboseLogging` is a SchemaQuench setting. It governs informational output from your own scripts: `PRINT` and low-severity messages on SQL Server, `RAISE NOTICE` and `RAISE WARNING` on PostgreSQL. SchemaSmith's own progress messages always appear. MySQL and MariaDB scripts' informational output is not logged, so the setting has no effect there.

---

## Run identity settings

SchemaQuench writes the [run identity](deployment-summary-report.md#run-identity) into every deployment summary. On GitHub Actions, Azure DevOps, GitLab and Jenkins it is read from the pipeline's environment with no setup. These settings override what was detected, field by field, or supply it where nothing is detected. They usually change with every run, so they are passed as a switch or an environment variable more often than in a file:

```bash
SchemaQuench --RunLabel:2026.11.3 --RunEnvironment:production
export SmithySettings_RunLabel=2026.11.3
```

| Setting | Fills |
| --- | --- |
| `RunLabel` | `run.label`: a release number, a ticket. |
| `RunCommit`, `RunBranch`, `RunRepository` | `run.source`. |
| `RunPipeline`, `RunPipelineRunId`, `RunUrl`, `RunActor`, `RunEnvironment` | `run.ci`. With no CI system detected, `run.ci.provider` is `Other`. |

On Octopus Deploy, whose variables are not in the environment, pass them in the step's command line: `--RunLabel:#{Octopus.Release.Number} --RunEnvironment:#{Octopus.Environment.Name} --RunPipeline:#{Octopus.Project.Name}`.

---

## Exit Codes

| Code | Condition | Recommended action |
|---|---|---|
| `0` | Normal completion. Also: run with no arguments on an install nobody has configured, the tool prints which settings file it read and the settings to fill in, and runs nothing. That run exits `0` on purpose: a package manager checks a new install by launching the tool bare, and a fresh install has a settings file with every setting blank. It also means a pipeline step whose settings never arrived passes without deploying anything -- give a pipeline its settings through `SmithySettings_` environment variables or `--ConfigFile`, either of which skips this screen, so a missing value fails the run instead. | None -- the operation succeeded. |
| `1` | Finished, but did not produce everything asked: SchemaQuench downgraded a feature the target lacks, under `UnsupportedFeaturePolicy: warn` (listed in the deployment summary); DataTongs skipped a table (it does not exist in the source, has no key columns, or its `KeyColumns` are malformed), left out a column whose type cannot be delivered, did not write a merge script because the MySQL source is older than 8.0, or could not wire a script's data token (see [DataTongs -- Exit code](datatongs.md#exit-code)); SchemaTongs left an object out of the package (invalid or skipped script, encrypted module, empty definition) | The skipped tables or objects and the reason for each are in the progress log (and, for DataTongs, the error log). Fix the cause and re-run. |
| `2` | Failed, for a reason you can fix: a command-line argument was not recognized, a required setting is missing (such as the platform), SchemaTongs or DataTongs cannot connect to the source database, the package cannot be loaded, a validation script, product script or version check failed, a target was refused, or a `TemplateTargets` rule was broken. Also: SchemaQuench -- one or more database quenches failed; SchemaTongs -- one or more tables failed to extract; DataTongs -- one or more tables failed to extract; SchemaShears -- the patch request cannot be built (missing source or manifest, output already exists, unknown drop category). And: run with no arguments, no `SmithySettings_` environment variables and no settings file in the current directory or the tool's folder, the tool names both places it looked and runs nothing | Check the progress and error logs for what failed and why. Fix the cause and re-run. |
| `5` | SchemaQuench `--Drift`: a deploy would change at least one target -- it has drifted from its package. See [Drift Checks](schemaquench.md#drift-checks). | Read the summary's `drift` section for what differs; deploy, or update the package from the database. |
| `3` | Unhandled exception -- a defect in the tool | An unexpected error occurred. The exception is logged to both the progress and error logs before exit. Please report it with the log contents. Also used when the account could not install or replace SchemaSmith's helpers; that message names the grant, and it is not a defect. |
| `4` | Log backup failure | The tool completed its main work successfully but couldn't back up the log files. Check directory permissions and disk space in the log directory. The base log files may still be readable even though the backup failed. A run that did not succeed keeps its own code (`1`, `2` or `3`) when its logs cannot be archived, and a collision with another run's backup is retried, never reported as `4`. |

`--ExitNonZeroOnWarning` (or the `ExitNonZeroOnWarning` setting) turns a `0` into a `1` when the run logged a warning, and the run's last lines list them: the first line of each, up to 50. Every other code is unchanged. When more than one applies, the order is `2`, then `5`, then `1`. SchemaQuench's `--ExitZeroOnDowngrade` (or the `ExitZeroOnDowngrade` setting) goes the other way for a run that finished with a downgrade: it exits `0`, while the deployment summary still says `Incomplete` and lists each one. `ExitNonZeroOnWarning` is applied after it, so with both set a run that logged a warning still exits `1`.

---

## Quick Reference

```bash
# Run with defaults (settings file in current directory or tool directory)
SchemaQuench

# Custom config file
SchemaQuench --ConfigFile:staging.json

# Custom log directory
SchemaQuench --LogPath:/var/log/quench

# Override connection via environment
export SmithySettings_Target__Server=prod-db
export SmithySettings_Target__User=deploy
export SmithySettings_Target__Password=s3cret
SchemaQuench

# Override connection via CLI (platform-appropriate connection string)
SchemaQuench --ConnectionString:"Host=prod-db;Database=mydb;Username=deploy;Password=s3cret;"
```

---

## DropSchemaBoundDependents

**SQL Server only.** Controls whether SchemaQuench drops a `SCHEMABINDING` view or function that is
blocking a column change, so the change can be applied and the module recreated afterwards. Three tiers
compose to produce the effective value, resolved environment → product → template.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropSchemaBoundDependents` in `SchemaQuench.settings.json` (or `SmithySettings_DropSchemaBoundDependents` environment variable) | `false` |
| Product | `DropSchemaBoundDependents` in `Product.json` | `false` |
| Template | `DropSchemaBoundDependents` in `Template.json` | (inherit) |

### The problem it solves

SQL Server refuses to alter a column while a schema-bound module references it, failing with error 4922 —
"one or more objects access this column" — which names neither the module nor what to do about it. Left
off, SchemaQuench reports the same refusal but names the blocking module, the column it blocks, and the
remedy. Turned on, it drops the module instead, applies the column change, and the after-tables object
pass recreates the module **from your package**.

### Your scripts must be in the after-tables slot

SchemaSmith does not save and replay the definition it found on the server. Your package is the authority
on what the module should be; the copy on the server is only whatever happens to be deployed. So the
recreate comes from your own script, and that script has to run **after** the table work.

Put schema-bound modules in a folder on the `AfterTablesObjects` slot. The default templates already
include `SchemaBound Views/` and `SchemaBound Functions/` for this, and **SchemaTongs writes schema-bound
views and functions into those folders automatically on extraction** — whether or not this setting is on
— so an extracted package is already shaped correctly the day you turn it on. A module left in the
ordinary `Views/` or `Functions/` folder is recreated before the table work rather than after it.

### Permissions come back with the module

A `DROP` takes the grants, an owner set on the module and its extended properties with it, and your script
does not carry them. SchemaQuench captures them before the drop and puts them back once the after-tables
pass has recreated the module (see [Preserved Permissions](schemaquench.md#preserved-permissions)).

### What it will not do

A module **your package does not declare** is refused, by name and before anything is dropped. Nothing in
the run could recreate it, so dropping it would lose it. Add its script to a schema-bound folder, or remove
its `SCHEMABINDING`.

An **encrypted** module (`WITH ENCRYPTION`) is refused even with the setting on, and refused *before*
anything is dropped. `OBJECT_DEFINITION` returns `NULL` for one, so it cannot be scripted from the server
by SchemaSmith, by SchemaTongs, or by you — dropping it would be unrecoverable. Remove the encryption or
the `SCHEMABINDING` to proceed.

Indexed views are unaffected either way. Those are already dropped and recreated around column changes.

```json
// Template.json — this template's schema-bound modules are safe to cycle
{ "DropSchemaBoundDependents": true }
```
---

## DestructiveChangePolicy

A package that stops declaring a table or a column has the deploy drop it -- and its rows or values with it.
`Target:DestructiveChangePolicy` decides what a deploy does about that, per environment:

| Value | Effect |
|---|---|
| `allow` | The table, column or policy is dropped, with an information line in the log. |
| `warn` (default) | The same, with a `WARN` line per change, and each one listed in the [deployment summary](deployment-summary-report.md#destructive) with its table's row count. The exit code is unchanged: a deliberate removal is not a failure. `--ExitNonZeroOnWarning` turns it into `1`. |
| `fail` | The step is refused before anything in it is dropped, naming each change and its row count, and the database fails (exit code `2`) -- unless the change is named in `Target:AcceptDestructive`. |

`Target:AcceptDestructive` names the changes that are intended, as `schema.table` (every change to the table) or
`schema.table.column`, separated by `;` or `,` or as a JSON array; on MySQL and MariaDB the schema is the database.
Names compare without delimiters, and as the target compares them: PostgreSQL keeps case apart, SQL Server follows the
database's collation, and MySQL and MariaDB follow `lower_case_table_names` for a table and ignore case for a column.
Spell a name as the refusal prints it and it always matches. A named change goes ahead under any policy and is recorded as
accepted; an unnamed one is still refused, so the list is not a switch that lets everything through. A refusal stops the
whole step, so the changes named beside it are not made in that run either. Set the list for the run
that makes the change -- on the command line or in the pipeline -- not in the package: a package travels to every
environment, and an acceptance in it would carry itself into production. An unknown policy value stops the run with
exit code `2`, because a typo must not quietly disarm the setting.

**What counts.**

- A table dropped because the package no longer declares it. A table handed to a `CustomTableDrop` hook counts too,
  since the hook is your code; its line says `handed to the drop hook` and names the hook instead of `dropped`.
- A column dropped for the same reason -- including a column a rebuild leaves out.
- PostgreSQL: a row-level security policy dropped from a table the package declares because the package does not declare
  the policy, whether it left the package or [was made by hand](table-json.md#row-level-security-policies-postgresql).
  Without it, roles may see rows it hid. Accept it as `schema.table.policy`; it has no row count.
- A column type change that rounds or cuts the values already there without an error: a smaller decimal scale or
  fractional-second precision, a timestamp or datetime into a date, a float or a decimal with a fraction into an
  integer, a double into a single-precision float, a 64-bit integer into a double, PostgreSQL `json` into `jsonb`
  (duplicate keys collapse). A pair SchemaQuench has no rule for counts too, one the server turns out to refuse among them.
- A column dropped and added again, whatever the reason, such as its generated or computed status: a plain column's stored values
  are replaced by the expression's, and a generated column turned plain comes back empty where the engine cannot keep
  its values (MySQL and MariaDB always; PostgreSQL before 13). On SQL Server, a plain column declared computed, and a
  computed column declared plain, `PERSISTED` or not, and an XML column made a column set or the other way round. A key is
  [refused](table-json.md#computedgenerated-columns) instead.
  One that becomes an `IDENTITY` keeps its values and does not count.

**What goes with a column.** An index, key, check constraint or statistics object that uses the column goes with it, and so
does a foreign key of another table that references it. Under `fail`, the refusal and the summary's `detail` name each one
the package does not declare, because nothing puts it back: `column dbo.Orders.Code dropped together with index dbo.Orders.ux_code`.
A foreign key of another table that the package does not declare also gets a warning of its own, in a preview too, under `allow` and `warn`.
Accepting the column accepts their loss too. MariaDB before 10.2.22 cannot list its check constraints, so none is named there.

On PostgreSQL, a view or other object that reads the column and is not
in the package [stops the deploy](schemaquench.md#a-column-you-remove-on-postgresql) under any value of this setting.

A drop the deploy does not make is not destructive: with `DropTablesRemovedFromProduct` or
`DropColumnsRemovedFromProduct` off, or under `PreventDrop`, nothing is dropped and nothing is refused. A change the
engine refuses when the data does not fit (a length cut, an integer narrowing, `NOT NULL` over existing nulls) fails the
deploy on its own and is not listed -- except on MySQL and MariaDB without a strict `sql_mode` (`STRICT_TRANS_TABLES` for
InnoDB, or `STRICT_ALL_TABLES`), where the engine clamps, cuts or zeroes the value instead, so every such narrowing is
listed, and a nullable column made `NOT NULL` is too. A partitioned table removed from the product is refused by its own
guard, whose message the deploy stops on. Name a type change or a replaced column in `Target:AcceptDestructive` as
`schema.table.column`.

**Row counts are the catalog's estimate**, never a count of the table: SQL Server `sys.partitions`, PostgreSQL
`reltuples` (unknown until the table has been analyzed), MySQL and MariaDB `INFORMATION_SCHEMA.TABLES.TABLE_ROWS`.
The summary says which with `rowSource`.

**Under `fail`, what has already run stays.** The refusal comes before the step drops anything, but the steps before it
-- new tables and columns, `Before` scripts -- have run; a re-run converges. To check a deploy without changing
anything, preview it: `--WhatIf` under `fail` lists every change it would refuse and exits `2`, which makes it a CI gate.

## DropTablesRemovedFromProduct

Controls whether SchemaQuench drops tables that exist in the database, no longer appear in any table JSON file in the schema package, and were previously managed by this product, so the database stays clean as tables leave the package over time. Three tiers compose to produce the effective value, resolved environment → product → template. A template with no table JSON at all runs no table step, on every engine, so it drops nothing: an empty `Tables` folder is also what a scripts-only package looks like. When this product deployed tables to that database that no template declares any more, the run names them in one warning; drop them by hand, or remove a table while the template still declares another.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropTablesRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropTablesRemovedFromProduct` environment variable) | `true` |
| Product | `DropTablesRemovedFromProduct` in `Product.json` | `true` |
| Template | `DropTablesRemovedFromProduct` in `Template.json` | (inherit) |

A `false` at any tier is sticky — it locks the effective value to `false` for all lower tiers and cannot be re-enabled by a more-specific setting. Absent (not set) inherits from the tier above. A `true` at a lower tier overrides an inherited `true` but never an ancestor's `false`. So a `false` at the environment or product level suppresses the drop pass for every template in that product: a package can declare "never auto-drop my tables" in its own `Product.json` without every operator setting the environment flag, and an environment can suppress all auto-drops without every package opting out.

> **Note:** The environment value must be `true` or `false`. Anything else -- `flase`, `0`, `yes` -- stops the run before any server is contacted, naming the setting, rather than reading as unset and falling through to the default. The same holds for every drop setting: `DropColumnsRemovedFromProduct`, `DropForeignKeysRemovedFromProduct`, `DropCheckConstraintsRemovedFromProduct`, `DropExcludeConstraintsRemovedFromProduct`, `DropStatisticsRemovedFromProduct`, `DropIndexesRemovedFromProduct`, `DropPeriodsRemovedFromProduct`, `DropEventsRemovedFromProduct`, `DropUnknownIndexes` and `DropSchemaBoundDependents`.

```json
// SchemaQuench.settings.json — turn off auto-drop for this environment
{ "DropTablesRemovedFromProduct": false }
```

```json
// Product.json — package declares its tables must never be auto-dropped
{ "DropTablesRemovedFromProduct": false }
```

```json
// Template.json — suppress auto-drop for this template only
{ "DropTablesRemovedFromProduct": false }
```

> **Note:** All tiers absent preserves existing behavior — if you haven't set any, table-drop-by-absence works exactly as it always has.

**Environment guidance:**

- **CI and local dev** -- `true`. Catch product areas that reference tables you plan to remove.
- **Test/staging** -- `true`. Same rationale, but verify the drop is intentional before promoting to production.
- **Production** -- Often `false`. Dropping a table is a hard drop with no built-in recovery. Teams that need rollback-friendly deployments should leave this off in production. Instead, write specialized migration scripts to rename or archive the table for a retention period before the actual drop.

**The rollback-friendly removal pattern:**
1. Remove the table from your product definition.
2. Keep `DropTablesRemovedFromProduct: false` in the production config.
3. Write a migration script that renames or archives the table (or verifies no dependencies remain).
4. After the retention period, either enable the setting for one deployment or add an explicit DROP in a migration script.

For an alternative that keeps auto-drops on while still protecting data, see [Recyclebin -- Soft-Drop and Restore Hooks](recyclebin.md) (posture 2: drop-but-recoverable via the `SchemaSmith.CustomTableDrop` / `SchemaSmith.CustomTableRestore` hooks).

**Partitioned tables are never dropped by absence -- the run fails instead.** A partitioned table holds data spread across every partition, and no declaration can tell SchemaSmith that data is disposable. So a guard inspects each table selected for drop-by-absence and, on finding it partitioned, refuses to drop it and **fails the run closed** (exit code `2`) rather than proceeding. This applies however the table came to be partitioned -- one a DBA partitioned by hand and one SchemaSmith itself deployed from a declared `Partitioning` block (MySQL/MariaDB) or `PartitionScheme` / `PartitionColumn` (SQL Server) are equally protected. The failure names the table and tells you to drop it manually or mark it `PreventDrop`:

```
Partitioned table(s) skipped by drop-by-absence guard; drop manually or mark PreventDrop.
  Partitioned table removed from product, not dropped (data-loss guard): <table>
```

Partition detection is per engine: `sys.partitions` on SQL Server (heap or clustered index), a partitioned parent or an `ATTACH`ed child partition on PostgreSQL, and `INFORMATION_SCHEMA.PARTITIONS` on MySQL and MariaDB.

This is a safety net for the case where a partitioned table was never marked, not the primary mechanism. `PreventDrop` takes precedence and remains the intended way to protect a table from drop-by-absence: a table marked `PreventDrop` never reaches the guard at all -- the drop is skipped, the run succeeds, and the skip is recorded as a line that names the table, says it was `removed from product`, and ends `skipping drop (protected)`.

**MySQL and MariaDB: a foreign key in another database stops the drop.** The server does not drop a table or a column that such a key references, and the key is not SchemaQuench's to remove. When a removed table or column is referenced from another database, the deploy and `--WhatIf` stop with exit code `2` and name the key, its table and its database. The refusal comes before the step drops anything, but the steps before it -- new tables and columns, `Before` scripts -- have run; a re-run converges. Drop that key first, or keep the table or column in the package. A `--Drift` check does not stop: it reports the table or column as drift. A login with no rights on the other database does not see the key: its preview ends with exit code `0`, and its deploy with exit code `2` and the server's own error. The table or column stays.

---

## PreventDrop

Some tables you never want the deployment tool to drop -- not on a rollback, not when someone trims the package, not by accident. The `Drop…RemovedFromProduct` flags help while a table is still in the package, but they share a blind spot: they gate the by-absence drop pass, so they only "see" a table whose definition is still present. The moment you delete a table's `.json`, there's nothing left to carry a `false` -- and the table becomes a drop candidate. `PreventDrop` closes that gap. Set it on a table and SchemaSmith persists the intent *in the database itself*, so the protection outlives the table's own definition.

`PreventDrop` is a per-table boolean set in the table's `.json`, default `false`. When `true`, the table is never dropped by absence -- even after you remove it from the package entirely.

| Scope | Where to set | Default |
|---|---|---|
| Table | `PreventDrop` in a table's `.json` file | `false` |

```json
{
  "Name": "[Orders]",
  "PreventDrop": true,
  "Columns": [ /* ... */ ]
}
```

**Sticky by design.** The protection is persisted in SchemaSmith's ownership tracking, so it survives the table leaving the package. On SQL Server it's a `PreventDrop` extended property stamped on the table; on PostgreSQL, MySQL, and MariaDB it's a `PreventDrop` column on the `ProductOwnership` tracking table. Each run, while the table is still in the package, SchemaSmith refreshes the marker to match the package value -- so the stored protection always tracks what your JSON declares.

**Removed, not dropped.** When a protected table is later removed from the package, SchemaSmith reads the persisted marker, logs that it's retaining the table, and skips the drop. Its inbound foreign keys -- constraints on *other* tables that reference the protected table -- are preserved too, so the table stays fully wired into the schema rather than left as an orphan.

**Not a cascade flag.** Unlike `DropTablesRemovedFromProduct` (an environment → product → template cascade that *suppresses* the drop pass), `PreventDrop` is a positive, per-table guard that lives with the table and persists in the database. The cascade flag answers "should this deployment run the drop pass at all?"; `PreventDrop` answers "should this specific table ever be a drop candidate?" -- and keeps answering it after the definition is gone.

### Un-protecting a table

Because the marker is sticky, clearing it is a deliberate, reviewed step -- you can't un-protect a table by simply deleting its JSON, since that's exactly the case the stickiness defends against. Two ways to remove protection:

1. **Refresh, then remove.** Set `PreventDrop: false` and re-deploy while the table is *still* in the package. That run refreshes the sticky marker to `false`. Now remove the table from the package on a later deployment and it drops normally.
2. **Drop via migration script.** Write a migration script that drops the table explicitly. Migration scripts run outside the drop-by-absence pass, so they aren't gated by `PreventDrop` at all.

> **Tip:** Reach for the refresh-then-remove path when you want the removal to flow through the normal declarative pipeline; reach for the migration script when you want the drop recorded as an explicit, reviewable step in the package.

**Cross-engine.** Identical behavior on SQL Server, PostgreSQL, MySQL, and MariaDB -- the persistence mechanism differs per engine, but the contract is the same everywhere.

> **Note:** Ownership is reconciled against the live catalog on every run. If a protected table is dropped out-of-band -- by a migration script, a DBA, or a manual change -- SchemaSmith prunes its ownership record (including the sticky marker) because the table no longer exists in the catalog. No stale protection lingers to confuse a future deployment; the marker only ever protects a table that's actually there.

### Environment-level protection — the `PreventDrop` setting

Per-table `PreventDrop` protects tables you name one at a time. Sometimes you want the opposite default: an entire environment where the deployment tool should not remove things by omission -- production, a shared staging fleet, any target where an accidental drop is unacceptable. The **environment-level `PreventDrop`** setting is that blanket guardrail.

Set `PreventDrop: true` in `SchemaQuench.settings.json` (or the `SmithySettings_PreventDrop` environment variable) and, for the whole run, SchemaQuench suppresses the drop-by-absence passes for tables, columns, foreign keys, check and exclude constraints, statistics, product-owned indexes, unknown out-of-band indexes, full-text indexes (SQL Server), indexed views and their indexes and edge constraints (SQL Server), materialized views and their indexes and domain type `CHECK` constraints (PostgreSQL), application-time periods (MariaDB) row-level security policies (PostgreSQL) and scheduled events -- and none of those passes drops anything for being absent from the product, regardless of what any package, template, or table declares. It is off by default.

```json
{
  "PreventDrop": true
}
```

The value must be `true` or `false`. Anything else (`yes`, `1`, a typo) stops the run with exit code `2` before any server is contacted, naming the setting: a protection switch that cannot be read is not treated as off.

**It doesn't drop -- it doesn't explode.** A protected run still completes normally (exit code `0`). SchemaQuench applies every additive and modifying change as usual, skips the drops, and logs each table, column, foreign-key, constraint, statistic, index, full-text index, view, edge constraint, domain constraint, policy and period drop it withheld, recording them in the deployment summary under a `preventDrop` manifest -- so you get a precise list of what was *not* removed (`objectType` + `objectName`) without the run failing. The scheduled-event drop pass is simply off under protection, so an event is not listed. Read the manifest to see whether a package genuinely intends those removals; if it does, deploy that package to an unprotected environment, or clear protection deliberately.

**Transient drops are untouched.** Protection suppresses only removal *by absence*. An object that is still declared but has to be dropped and recreated to apply a change -- modifying an index or a constraint, dropping an index to alter the column it covers and putting it back (SQL Server), recreating a computed column whose expression changed (SQL Server) or a generated column whose expression changed (PostgreSQL before 17) -- reconciles exactly as it always does. Those drops are part of applying your declared schema, not removing something you left out, so protected mode never blocks them.

#### What `PreventDrop` does not cover

A full-text index the package no longer declares is kept, with one limit: if the same deploy changes a column the index covers, or the unique index it is keyed on, SQL Server will not make the change under it, so the full-text index is dropped, and the package has nothing to create it from again. The log and the summary list that drop.

An index that is kept on an indexed or materialized view still goes with a deploy that changes the view so that it no longer returns a column of the index. A warning and the summary name it.

**A row-level security policy (PostgreSQL) that is kept goes on deciding who can see which rows.** The deploy names each policy the package does not declare in a warning, which counts under `--ExitNonZeroOnWarning`. Declare it, or drop it by hand. See [Row-Level Security Policies](table-json.md#row-level-security-policies-postgresql).

**How it relates to the other controls.** Three layers, narrowest-winning intent:

- **`Drop…RemovedFromProduct` cascade** — per-object-type, four-tier (environment → product → template → table). Fine-grained: "should *this kind* of by-absence drop run *here*?"
- **Per-table `PreventDrop`** — a sticky, persisted guard on *one named table*, surviving its removal from the package.
- **Environment `PreventDrop`** — a whole-run blanket over every kind of object listed above. The simplest answer when the rule is "this environment does not drop."

They compose. The environment switch is the outermost guarantee; the cascade and per-table guards still apply beneath it for environments that aren't fully locked down.

**Cross-engine.** Identical behavior on SQL Server, PostgreSQL, MySQL, and MariaDB.

---

## RebuildPolicy

Controls when SchemaQuench replaces a table wholesale — building it fresh, copying the rows across and
swapping it in — instead of altering it in place. **Off by default.** A table that does not ask for a
rebuild never gets one, with one exception: on SQL Server a column with values that becomes an `IDENTITY` gets it in a
rebuild, because no other way keeps the values.

Two situations make a rebuild the better move:

- **Cost, on SQL Server.** SQL Server alters one column per statement, so a table with several pending
  column changes that each rewrite every row (a type change such as `INT` to `BIGINT`) pays one pass per
  column. A rebuild collapses those into a single copy. PostgreSQL, MySQL and MariaDB already receive every
  column change on a table in one `ALTER TABLE`, so the in-place path is a single statement there and a
  rebuild does not save passes.
- **Column order.** SQL Server and PostgreSQL cannot reorder existing columns in place, so a rebuild is the
  only mechanism that can make a deployed table match the order its package declares there. MySQL and
  MariaDB can (`ALTER TABLE … MODIFY … AFTER`), and under [`OnlineApply`](#onlineapply) `Prefer` or `Require`
  a table whose only drift is column order is put in declared order that way instead of being rebuilt.
  On SQL Server a column the deploy must replace rather than alter -- an identity removal, an encryption
  change, a column-set or computed-column change, a column declared `AnsiPadding: false` -- comes back at
  the end of the table, so with `OnOrderMismatch` that pending move counts as drift and the same deploy
  rebuilds instead, keeping the column in place.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `RebuildPolicyMode` / `RebuildPolicyThreshold` / `RebuildPolicyOnOrderMismatch` in `SchemaQuench.settings.json` | (inherit) |
| Product | `RebuildPolicy` in `Product.json` | (inherit) |
| Template | `RebuildPolicy` in `Template.json` | (inherit) |
| Table | `RebuildPolicy` in a table’s `.json` file | (inherit) |

A tier that declares nothing defers to the nearest level above that does. `{ "Mode": "NEVER" }` is the
floor only when **no** tier declares a policy — a table that declares nothing does not get `NEVER`, it
gets whatever its template, product or environment declared. When a level does declare one, it wins
whole; see *The levels replace, they do not blend* below.

```json
// Tables/dbo.Orders.json — rebuild once three or more column modifications pile up
{
  "Name": "[Orders]",
  "RebuildPolicy": { "Mode": "THRESHOLD", "Threshold": 3 }
}
```

| `Mode` | Behaviour |
|---|---|
| `NEVER` | **Default.** Always alter in place. |
| `ALWAYS` | Rebuild whenever a column modification or removal is detected for the table. |
| `THRESHOLD` | Rebuild when the number of pending **column modifications** reaches `Threshold`. |

`OnOrderMismatch` is a separate switch that composes with any `Mode`, so `{ "Mode": "THRESHOLD",
"Threshold": 3, "OnOrderMismatch": true }` means *rebuild if three modifications pile up **or** if the
deployed column order has drifted from the package*. Pairing it with the default `NEVER` —
`{ "OnOrderMismatch": true }` — asks for a rebuild on order drift and nothing else.

The comparison is of **relative** order across the columns the package and the table have in common, not
of absolute positions. Two consequences are worth knowing:

- **A dropped column does not cause a rebuild.** Removing a column from the middle of a table leaves a
  permanent gap in the engine's own column numbering. As long as the remaining columns are still in the
  declared sequence relative to one another, nothing is elected — otherwise a table that had ever lost a
  column would be rebuilt on every deploy.
- **A column added in the middle of the file does.** Every supported engine can only append a new column
  to the end of a table, so a package that declares one between two existing columns is genuinely out of
  order until the table is rebuilt.

**Only column modifications count toward `Threshold`** — the passes a rebuild actually eliminates.
Column additions, column drops, and index or constraint changes do not, because a rebuild does not save
that work: the indexes are rebuilt on the new table either way.

> **The levels replace, they do not blend.** The most specific level that sets a `RebuildPolicy` defines
> it completely. A table declaring `{ "Mode": "ALWAYS" }` does **not** inherit a product-level
> `Threshold` — it takes its own policy whole. This is deliberately unlike the `Drop…RemovedFromProduct`
> cascade, where the levels combine.

### What a rebuild costs

Stated plainly, because the policy is opt-in precisely so that you decide rather than SchemaSmith
guessing:

- It needs roughly **twice the table’s space** while the copy exists.
- It **holds a lock for the duration of the copy**. On a large table that is not a short operation.
- The rebuilt table has the **keys, unique indexes, check constraints and own foreign keys** of the old one from the moment it takes its place, each in the state it was in, and on PostgreSQL its exclusion constraints too. What the package changes or removes among them is changed or removed in a later step of the deploy. A few are **off until that later step**: one on a column whose type, collation or generated expression changes, when the package does not declare the key or check as it is; a foreign key or an exclusion constraint on such a column; and a key, check or foreign key the table did not have before. A row that breaks one of those is accepted in between, and the deploy then fails because it cannot be created. Stop writes to the table for the whole deploy when your change is one of these. If the deploy fails there, remove the rows that break the key or constraint and deploy again. An index that is not unique is built in a later step as well, so queries can be slower until then.
- The old table goes, and everything on it that the deploy cannot make again goes with it: an index, a constraint or a
  trigger the package does not hold. So a rebuild that would lose one is
  [refused](#when-schemaquench-refuses). Declared objects are rebuilt normally, and the scripts that create the table's
  triggers run after the rebuild. On SQL Server and PostgreSQL the table's grants, owner and comments or extended properties are carried across.
- On PostgreSQL every row is copied, including rows that [row-level security](table-json.md#row-level-security-policies-postgresql)
  hides from the deploy account.
- **Foreign keys other tables hold against it** come off for the swap. Each one is set aside and put back by
  the same deploy's foreign-key step as it was — trusted or untrusted and enabled or disabled on SQL Server,
  `NOT VALID` on PostgreSQL if it was, and over the rows it had on MySQL and MariaDB — including keys your
  package does not declare, such as another product's, or one from another database on MySQL and MariaDB.
  On MySQL and MariaDB a key is put back without checking rows (`foreign_key_checks = 0`), so a child row written
  between the swap and that step with no matching parent row is kept. The deploy warns about it, and
  [later deploys that declare the key fail](schemaquench.md#changed-keys-and-constraints) until it is corrected. On SQL Server and
  PostgreSQL a key that checked its rows stops the deploy on it.
  A deploy that fails before that step puts them back before it ends, or warns that one is off when the rebuilt table
  has no key for it yet. If the deploy is killed instead, the next one puts them back, on SQL Server enabled and trusted and on
  PostgreSQL validated and enforced, whatever state they had. For each key that comes back stronger than it was it
  prints a warning naming the state the key had and the state it has now, and its summary row carries the reason
  `restoredStrongerThanRecorded`. If existing rows violate such a key, that deploy stops and names the key, with the
  statement that adds it as it was. To make a key disabled or not trusted again afterwards, run what the warning
  prints: on SQL Server `ALTER TABLE ... NOCHECK CONSTRAINT` disables it, and `NOCHECK CONSTRAINT` followed by
  `CHECK CONSTRAINT` leaves it enabled and not trusted; on PostgreSQL drop it and add it again `NOT VALID`, or on
  PostgreSQL 18 `ALTER TABLE ... ALTER CONSTRAINT ... NOT ENFORCED`. A key your package declares follows its
  declaration instead: declare it with `Validated` or `Enforced` false. While a deploy that set keys aside is still
  running, another deploy into the same database — another product's — leaves them to it,
  printing a line for each and listing it in its summary as `waiting`. A key your package does not declare can
  only be put back when the rebuilt table still has what it references (the same columns, unchanged, under a
  declared primary key or unique constraint); otherwise the rebuild is refused and names the key.
- The rebuilt table is created with the table's storage, so it is written once. On SQL Server that is its
  filegroup and large-object filegroup, declared or not, and its declared data compression. On PostgreSQL it
  is its tablespace, `UNLOGGED` persistence, access method and storage parameters (its TOAST table's too) —
  each as the package declares it or, where it does not, as it was. On MySQL and MariaDB it is the table's
  options — row format, key block size, page compression, encryption, statistics settings and the rest — and its
  tablespace and data directory, the same way; a declared `Compression` and `AutoIncrementValue` are applied
  after, as they are in place. On PostgreSQL a declared tablespace the table is not on yet is where the rebuilt
  table is created: the move SchemaQuench refuses in place costs nothing extra in a rebuild, which rewrites the
  table anyway. On MySQL and MariaDB that move is still refused, before the rebuild.
- What the package does not say about a column stays as it was on PostgreSQL: the options of an identity or `serial`
  column's sequence, and the column's `Storage` and `Compression`.

> **MySQL and MariaDB:** those engines cannot roll DDL back, so a rebuild there wants a quiesced table.
> SchemaQuench makes the swap itself atomic and verifies the row count immediately before it, so the
> ordinary case fails safely with the original intact — but a row written by another session *during*
> the copy can still be missed. SQL Server and PostgreSQL do not have this exposure.

> **Previewing a rebuild.** Under `WhatIfONLY` the rebuild's whole sequence is printed and the table is recorded
> as `wouldRebuild`. On MySQL and MariaDB the preview also prints the in-place `ALTER TABLE … MODIFY COLUMN`
> the rebuild replaces and records those columns as `wouldModify`; the real run makes only the rebuild.

### When SchemaQuench refuses

Some tables carry state that a copy cannot reconstruct, so a rebuild is **refused outright** rather than
silently destroying it. The deploy stops and names the reason and the table; use Before/After migration
scripts for these.

| Engine | Refused when the table… |
|---|---|
| SQL Server | is system-versioned (temporal), is a ledger table, has Change Data Capture or Change Tracking, is published for replication, is partitioned (the table itself or any of its indexes on a partition scheme), is memory-optimized, is a graph node or edge table, stores FILESTREAM data or declares a FILESTREAM column, has an index on another filegroup whose `FileGroup` the package does not declare, or is referenced by a foreign key the package does not declare and the rebuild could not put back |
| PostgreSQL | is a partitioned table or a partition of one, inherits from or is inherited by another table, or is a member of a logical replication publication |
| MySQL | is partitioned |
| MariaDB | is system-versioned, has an application-time period (seen from MariaDB 11.4, where the catalog first reports periods), or is partitioned |

On every engine a rebuild is also refused when the table has an index the package does not declare and the deploy
would keep: an unknown one with [`DropUnknownIndexes`](#dropunknownindexes) off, or one the product no longer declares
with [`DropIndexesRemovedFromProduct`](#dropindexesremovedfromproduct) off. The rebuilt table has the declared
indexes only, so it would lose that index. Declare it, turn the setting on, or change the table with Before/After
migration scripts. On MySQL and MariaDB no setting drops an undeclared primary key, so one stops the rebuild whatever the
settings say: declare it. On SQL Server and PostgreSQL a table whose package declares no primary key keeps the one it has,
so that stops the rebuild in the same way.

The same goes for a check constraint, a foreign key on the table, an exclude constraint (PostgreSQL) or a statistics
object (SQL Server, PostgreSQL) that the package does not declare and the deploy would keep, because its setting
([`DropCheckConstraintsRemovedFromProduct`](#dropcheckconstraintsremovedfromproduct),
[`DropForeignKeysRemovedFromProduct`](#dropforeignkeysremovedfromproduct),
[`DropExcludeConstraintsRemovedFromProduct`](#dropexcludeconstraintsremovedfromproduct) or
[`DropStatisticsRemovedFromProduct`](#dropstatisticsremovedfromproduct)) is off for the run or the table. MariaDB
before 10.2.22 cannot say what a check is, so there an undeclared check stops the rebuild whatever the setting. A temporal foreign key on the table (`PERIOD`,
PostgreSQL 18) stops it too, because a package cannot declare one: drop the key in a Before script and create it again
in an After script.

**Triggers, and rules on PostgreSQL.** The old table takes them with it, so a rebuild is refused when the table has one that
no script creates again after the rebuild in the same deploy. A script counts when it is in a folder that runs after the
tables, such as `Triggers`, of the template that declares the table or of one later in `TemplateOrder`. These do not count:

- a run-once script that has already run on this database, because it does not run again;
- a script of a template that comes earlier in `TemplateOrder`, because it has already run in this deploy;
- in a later template, a script of any folder but the object folders.

A script in a folder that runs *before* the tables, such as `Functions`, runs a second time after the rebuild, whole, and
the log and the preview name it. That happens only when a second run can do nothing but create the trigger again. Such a
script may hold only:

- `CREATE TRIGGER`, or on PostgreSQL `CREATE RULE`, all on one table;
- `DROP TRIGGER` and `DROP RULE`, on SQL Server also behind `IF OBJECT_ID(...) IS NOT NULL`;
- `SET` statements;
- a function, procedure or view created with `OR REPLACE` or `OR ALTER`.

With anything else in it, an `INSERT` for example, the rebuild is refused: put the trigger's script in the `Triggers`
folder. Or set the table's `RebuildPolicy` to `NEVER`, and the table is altered in place and keeps its triggers. On MySQL and
MariaDB the deploy account sees a trigger only with the `TRIGGER` right on the table; without it, a trigger can be lost
unseen.

The refusal fires under `WhatIfONLY` too, so a preview shows the impossibility rather than leaving it to the
real run.

A rebuild is also **skipped** — quietly, and the table is altered in place instead — when this run has
promised not to remove anything by absence: `PreventDrop` is on for the environment, or the table has a
column the package no longer declares whose drop `DropColumnsRemovedFromProduct` is suppressing. A
rebuild builds the replacement from the declared definition alone, so it would remove that column
anyway; declining the rebuild costs an in-place alter, taking it costs the data the protection existed
to keep.

`--Validate` reports `SS-TBL-001` when a policy sets `Mode: "THRESHOLD"` without a `Threshold` — that
policy cannot be evaluated, so it is an error rather than a setting that quietly does nothing.

---

## Timeouts and contention

A deploy changes tables other sessions are using. By default nothing limits how long it waits for them: SQL Server and
PostgreSQL wait for a lock forever, and MySQL and MariaDB wait up to a year for the lock DDL takes. On PostgreSQL a
waiting `ALTER TABLE` is worse than slow -- every new query on that table queues behind it. Three settings, all under
`Target`, bound the wait:

| Setting | Default | Effect |
|---|---|---|
| `Target:LockTimeoutSeconds` | _(engine default)_ | How long one statement waits for a lock another session holds, 1--86400. Set on every connection the deploy opens, so it covers SchemaSmith's procedures, your scripts and data delivery alike. On MySQL 5.7 and MariaDB a read of the catalog that meets a table another session's DDL holds waits it twice. |
| `Target:ContentionRetryAttempts` | `20` | How many times a statement that timed out waiting for a lock, lost a deadlock, or (MySQL and MariaDB) found a table being changed by another session's DDL (error 1684) is run, 1--100 (`1` = no retry). |
| `Target:CommandTimeoutSeconds` | `0` | How long any one command the deploy sends may run, SchemaSmith's own steps included; `0` for no limit, and at most `2000000` (about 23 days). The client stops a command that runs longer, so leave room for the slowest of them on a busy server (SchemaSmith's own table step has taken 15-29 seconds on MySQL and MariaDB under load). How a script is stopped on MySQL and MariaDB is below. |

What each engine is told:

| Engine | Statement on each connection |
|---|---|
| SQL Server | `SET LOCK_TIMEOUT <seconds x 1000>` |
| PostgreSQL | `SET lock_timeout = '<seconds>s'` |
| MySQL, MariaDB | `SET SESSION lock_wait_timeout = <seconds>, SESSION innodb_lock_wait_timeout = <seconds>` (the first bounds the metadata lock DDL waits for, the second a row lock) |

**What is retried.** Only work that is safe to run again: SchemaSmith's own table, index, constraint, foreign-key and
view steps, and the kindle. Each retry waits a little longer than the last (full jitter, at most 2 s), so the longest a
statement can spend waiting is about `ContentionRetryAttempts x (LockTimeoutSeconds + 2)` seconds, and on MySQL 5.7
and MariaDB, for a step whose catalog read meets a held table, about `ContentionRetryAttempts x (2 x LockTimeoutSeconds + 2)`. Your scripts
(object, migration, setup, product) and data delivery are never retried: they stop at the first timeout, and
`--ResumeQuench` continues from there once the other session lets go.

**When it gives up.** A target whose lock wait runs out fails like any other failed target -- exit code `2` -- with a
first line that says what happened: which setting, which step and how many attempts, or for one of your scripts, which script. The [deployment summary](deployment-summary-report.md)
records the failure with `kind: lockTimeout` (or `commandTimeout`), lists each statement that had to wait in
`lockWaits[]`, and echoes the three settings in `run.settings`. A command stopped by `CommandTimeoutSeconds` is not
retried: it would only run as long again.

**SQL Server: a timed-out statement in your own script.** A lock timeout ends a DDL statement's whole batch, but ends
a data statement (`UPDATE`, `INSERT`, `DELETE`) on its own and lets the batch go on to the next one. SchemaQuench sees
the timeout either way and fails the script, so the deploy stops there, but statements of the same batch after the one
that timed out may already have run. Make a script that must apply all or nothing a transaction with `XACT_ABORT ON`.

**MySQL and MariaDB: a script that runs past `CommandTimeoutSeconds`.** It is stopped with its whole batch:
SchemaQuench closes the script's session from a second connection. The statement then running may still finish, the
statements after it do not run, and the script fails and is not recorded as run. Three edges:

- **No second connection.** When the account's connection limit, or the server's, leaves no room for a second
  connection, the statement cannot be stopped. One that finishes within five seconds of the limit runs to the end, the
  script carries on, and the run logs a warning after the script's path: `A statement ran <n> s, past the <limit> s
  limit (Target:CommandTimeoutSeconds), and could not be stopped: no second connection could be opened to stop it (the
  account's connection limit, or the server's). It ran to the end.` It counts toward
  [`ExitNonZeroOnWarning`](#exit-codes) like any other warning. One still running five seconds past the limit is cut
  off at the client and fails the script; the server may go on running it.
- **Behind a connection proxy.** SchemaQuench stops a session only once it has confirmed the session is the script's
  own (the same user from the same host, in its database, running a statement of the script; for a script that calls a
  procedure, whose session shows the procedure's statement instead, the same user, host and database). Behind a proxy,
  or with a connection string that names several servers, the second connection can reach a different server, where the
  session cannot be confirmed; the statement is then not stopped, as above, with a warning or failure that says why.
- **Finished at the limit.** A session already idle when the limit passes has finished its batch, and the script
  counts as run.

Unset, `LockTimeoutSeconds` changes nothing about how a deploy waits, so a pipeline that ran before runs the same
after upgrading. For a deploy into a database that is serving traffic, 5--30 seconds is a sensible start.

## OnlineApply

Changing an index or a column on a table in use takes locks while the change runs, and on a large table that can be
long enough to stall the application. Engines have lower-lock forms of many of these statements. `OnlineApply` lets a
deploy use them, per environment, with a per-table override.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `OnlineApply` in `SchemaQuench.settings.json` (or the `SmithySettings_OnlineApply` environment variable, or `--OnlineApply=Prefer` on the command line) | `Off` |
| Table | `OnlineApply` in the table's `.json` | inherits the environment |

| Value | Effect |
|---|---|
| `Off` (default) | The plain statements, exactly as a deploy has always run them. |
| `Prefer` | The online form wherever the engine's version and edition allow it, and the plain form otherwise. |
| `Require` | The online form for each change the engine's table below lists, or the deploy is refused, naming each statement that could not run online. On SQL Server and PostgreSQL the refusal comes before any existing index, key or column on the table changes (a column the deploy adds is added first); MySQL and MariaDB cannot take DDL back, so there it stops the deploy at that statement. A change the table does not list runs as written, under `Require` too. |

The value is not case-sensitive. Anything other than `Off`, `Prefer` or `Require` stops the run with exit code `2`
before any server is contacted: `OnlineApply must be Off, Prefer or Require, not '<value>'.`

It is off by default because each online form costs something you did not ask for: an online index build takes about
twice the space and the time, a resumable one leaves its progress behind if the deploy's session ends, a PostgreSQL
`CONCURRENTLY` build that fails leaves an invalid index to clean up, and a MySQL instant change spends one of the
table's row versions. Those are deployment-window decisions, so you opt in per environment.

The [Deployment Summary](deployment-summary-report.md#details) says which form each change used: `mode` is `online`,
`instant` (MySQL and MariaDB), `resumable` (SQL Server) or `unavailable` (the plain form, where the online one could not
be used). A change OnlineApply has no form for, on a table under `Prefer` or `Require`, runs as written: its `mode` is
`notCovered` and its progress-log line ends `(not covered by OnlineApply)`. A change has no `mode` when `OnlineApply` is
`Off`, and the progress log says the same thing, with the reason for an offline one.

A table this deploy creates is empty, so its indexes are built the plain way whatever `OnlineApply` says.

### SQL Server

Online operations need Enterprise, Developer or Evaluation edition, Azure SQL Database or Managed Instance, on SQL
Server 2012 or later. Standard, Web and Express have none at any version: there `Prefer` deploys with the plain
statements, and `Require` is refused at the start of the deploy, naming the tables that asked for it.

| Change on an existing table | Under `Prefer` or `Require` |
|---|---|
| A new index, primary key or unique constraint, or a changed index that is not unique, built again | `WITH (ONLINE = ON)` |
| A changed primary key, unique constraint or unique index | replaced the plain way, in one transaction with the drop of the old one, which holds the table until the new one is built. Its `mode` is `unavailable`, and `Require` refuses it |
| A compression or fill-factor rebuild, including an XML compression change | `ALTER INDEX … REBUILD WITH (…, ONLINE = ON)`; for a table's own compression or XML compression (its heap or its clustered index), `ALTER TABLE … REBUILD WITH (…, ONLINE = ON)` |
| A changed clustered index that is not unique, dropped to be built again | dropped `WITH (ONLINE = ON)` |
| A column whose type, length, nullability or collation changes (SQL Server 2016+) | `ALTER COLUMN … WITH (ONLINE = ON)` |
| A columnstore, XML, spatial or JSON index, or any index on a memory-optimized table | built the plain way: none has an online build here |

To change a unique key on a table under `Require`, set the table's `OnlineApply` to `Prefer` for that deploy and run it
when the table can be held. The old key stays in force until the new one is built; see
[Changed Keys and Constraints](schemaquench.md#changed-keys-and-constraints).

A column change runs offline when SQL Server cannot make it online: a text, ntext, image, CLR or FILESTREAM column on
either side of the change, an XML column bound to a schema collection, an Always Encrypted column, and a table that is
system-versioned, memory-optimized, has change tracking or merge replication, or has a columnstore index. So does every
column change in a deploy that changes a column under a schema-bound security policy, because the policy comes off and
back in one transaction with them.

A key, unique index, foreign key or check on the column may have to come off for the change too, and the two settings
differ there:

- **`Prefer` keeps the rule on.** It comes off and goes back in one transaction with the change, so the change runs
  offline and holds the table. The log line ends `(offline: …)` with the reason. When this happens to one table, the
  other `Prefer` tables whose columns change in that deploy run offline too.
- **`Require` keeps the table free.** The change runs online, and the rule is off until the steps after it put it back. A
  row it refuses can get in meanwhile, and the deploy then fails. The deploy and its preview log a warning that names
  each rule that is off, which counts under `--ExitNonZeroOnWarning`.

Everything else runs as written, under `Require` too. A check constraint or foreign key added to an existing table
scans it to check the rows, and SQL Server has no online form for either: its log line ends
`(not covered by OnlineApply)` and its summary row's `mode` is `notCovered`. Before a column changes online, the deploy
first counts the stored rows each declared check on that column would refuse. If any
row fails, the deploy stops with exit code `2` before anything is changed, and the log names each check with its count.

### OnlineApplyMaxDuration

From SQL Server 2019, `OnlineApplyMaxDuration` (whole minutes, 1 to 10080) makes each new index a resumable build:
`CREATE INDEX … WITH (ONLINE = ON, RESUMABLE = ON, MAX_DURATION = n MINUTES)`. A primary key or unique constraint, an
index over a computed or `timestamp` key column, and an index on a table with a columnstore index are built online
without it, because SQL Server refuses a resumable build there. Unset, nothing is resumable. A value that is not a
whole number from 1 to 10080 stops the run with exit code `2` before any server is contacted, on every engine.

When the time runs out SQL Server pauses the build and **ends the deploy's session**, so the deploy fails at that
statement. A paused build blocks every other change to its table, so the next deploy deals with it first, whatever its
own settings: it resumes the build when the package still declares the index, and abandons it when it does not.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `OnlineApplyMaxDuration` in `SchemaQuench.settings.json` (or `SmithySettings_OnlineApplyMaxDuration`, or `--OnlineApplyMaxDuration=60`) | _unset_ |

### PostgreSQL

Every supported version has these forms, and PostgreSQL has no editions. A `CONCURRENTLY` statement cannot run inside
a transaction, and each step of a deploy is one, so SchemaQuench runs them as soon as the step that needs them has
finished, each on its own. The progress log marks each one `(online, after this pass)`.

| Change on an existing table | Under `Prefer` or `Require` |
|---|---|
| A new index, or one that is not unique built again because it changed | `CREATE INDEX CONCURRENTLY` |
| A new primary key or unique constraint | its unique index built `CONCURRENTLY`, then `ADD CONSTRAINT … USING INDEX` |
| A changed primary key, unique constraint or unique index | built `CONCURRENTLY` under a temporary name beside the old one, then put in its place in one short transaction |
| An index the package no longer declares | `DROP INDEX CONCURRENTLY` |
| A new check constraint or foreign key | added `NOT VALID`, then `VALIDATE CONSTRAINT` on its own |
| A constraint declared validated that is `NOT VALID` on the server | `VALIDATE CONSTRAINT` on its own |
| An exclusion constraint, a `WITHOUT OVERLAPS` key, or any index on a partitioned table | built the plain way: PostgreSQL has no concurrent build for them |
| A foreign key on a partitioned table, before PostgreSQL 18 | added the plain way: `NOT VALID` is refused there |

A column change runs as written, under `Require` too: PostgreSQL has no lower-lock form for it, and a type change such as
`integer` to `bigint` rewrites the table under `ACCESS EXCLUSIVE`. Its log line ends `(not covered by OnlineApply)` and
its summary rows' `mode` is `notCovered`. A check constraint or a changed key on a column whose type changes goes back on in
that same step, under the lock the rewrite already holds, so stored rows it refuses roll the column's change back and
leave the old one in force.

A changed index that is not unique is dropped inside its step and built again after it, so the table is without that index
between the two. A unique one stays until its replacement, built as `ss_swap_` followed by sixteen hexadecimal digits,
takes its place; when the rows refuse the new one, the deploy fails, the temporary index is removed and the old one stays.
A concurrent build that fails (a unique index over duplicate rows, a lock that timed out) leaves an invalid
index behind: SchemaQuench drops it and builds once more, and a second failure fails the deploy with the invalid index
removed. The drop waits for the same sessions the build did, so when another session still holds the table it cannot
run either: the deploy says so and leaves the index invalid -- queries do not use it -- and the next deploy finds it
invalid and builds it. With `OnlineApply` set, set [`Target:LockTimeoutSeconds`](#timeouts-and-contention) too, so a
build blocked behind a long transaction gives up instead of holding up the deploy.

A validation the rows fail fails the deploy as a plain add would, and leaves the constraint `NOT VALID`: new rows are
checked, the ones already there are not. Every later deploy validates it again, with `OnlineApply` on or off, and fails
until the rows are right; `--Drift` reports it until then. To keep it `NOT VALID`, declare `"Validated": false`. A
constraint someone else left `NOT VALID` is not touched, unless the package declares `Validated` true for it. 2026.12.0 kept
no record of the ones it left, so those are not touched either, and nor is one whose table was renamed before its rows were
corrected. This lists every one there is; validate each with `ALTER TABLE … VALIDATE CONSTRAINT …`:

```sql
SELECT conrelid::regclass AS table_name, conname FROM pg_constraint
 WHERE contype IN ('c', 'f') AND NOT convalidated;
```

A changed check constraint or
foreign key is added `NOT VALID` under a temporary name beside the old one, validated, and only then put in the old one's
place; when the rows refuse it, the deploy fails, the temporary one is removed and the old one stays as it was. The
temporary name is `ss_swapc_` (a check) or `ss_swapf_` (a foreign key) followed by sixteen hexadecimal digits.

A run that is stopped part-way can leave a temporary index, check or foreign key on the table, where it refuses rows the
one in force allows. `--Drift` reports it and the next deploy removes it. The digits are made from the name of the object
it was to replace, and only a name that matches one on that table is removed. A `Require` refusal rolls back the step it stops. `OnlineApplyMaxDuration` does not
apply to PostgreSQL.

### MySQL and MariaDB

SchemaQuench asks the engine for the lightest form and lets it decide. Each statement below is sent with
`ALGORITHM=INSTANT` where that can apply (MySQL 8.0.12 and later, MariaDB 10.3 and later), then with
`ALGORITHM=INPLACE, LOCK=NONE`, then on MariaDB 11.2 and later with `ALGORITHM=COPY, LOCK=NONE` (a copy that does not
block writes), and a form the engine refuses moves on to the next. Under `Prefer` the last step is
the statement as written, recorded as `unavailable` with the engine's reason; under `Require` the deploy stops at that
statement, naming it.

| Change on an existing table | Forms asked for |
|---|---|
| A column added | `INSTANT`, then `INPLACE, LOCK=NONE`; the column goes `AFTER` the declared column before it |
| A column's new or changed check, a new column with one, and a changed expression of a generated column with one (MariaDB) | `ALGORITHM=COPY, LOCK=NONE` only, from MariaDB 11.2: MariaDB reads the rows against the check only when it copies the table. Before 11.2, and under `Off`, it is a plain `ALGORITHM=COPY`, which blocks writes while it runs, and `Require` refuses it before 11.2. A new column that starts `NULL`, with a check `NULL` passes, is added without the copy |
| A column the package no longer declares | dropped `INSTANT`, then `INPLACE, LOCK=NONE` |
| A column whose definition changes | `INSTANT`, then `INPLACE, LOCK=NONE` (a `VARCHAR` widened within its length class is instant on MariaDB; a type change needs the MariaDB 11.2 copy) |
| A new index, or one built again because it changed, and an index dropped | `INPLACE, LOCK=NONE` |
| A unique key whose only change is `WITHOUT OVERLAPS` (MariaDB 11.4 and later) | `ALGORITHM=COPY, LOCK=NONE` only: MariaDB applies nothing when the lighter forms are asked for this change. Under `Off` it is a plain `ALGORITHM=COPY`, which blocks writes while it runs |
| A table whose `RebuildPolicy` sets `OnOrderMismatch`, rebuilt only because its columns are out of order | its columns are moved into order in one statement (`MODIFY COLUMN … AFTER`), instant on MariaDB 10.4 and later, instead of the rebuild. A table with a generated column is still rebuilt; a system-versioned table (MariaDB), and one with an expression default below MySQL 8.0.13, is not moved in place either, and the rebuild it would need is [refused](#when-schemaquench-refuses), so the deploy stops |

The [Deployment Summary](deployment-summary-report.md#details) records `instant`, `online` (`INPLACE, LOCK=NONE`) or
`unavailable`. Under `WhatIf` the preview shows each statement with its position and the forms it would ask for, and
the preview's changes carry no `mode`: only the engine can say which form it accepts.

Under `Off` a new column is added at the end of the table, as it always has been. Under `Prefer` or `Require` it goes
where the package declares it, so the table needs no rebuild to put its columns in order. MySQL adds a column
instantly anywhere from 8.0.29 (8.0.12 to 8.0.28 only at the end of the table), and MariaDB from 10.4 (10.3 only at the
end); elsewhere the add runs `INPLACE, LOCK=NONE`.

The engine refuses both forms for some changes, and they run as written under `Prefer`: a column added to a table
that has a full-text index, for example.

**Row versions (MySQL 8.0.29 and later).** Each statement that adds or drops columns instantly spends one of the
table's row versions: 64 through MySQL 9.0, 255 from 9.1. Within 8 of the limit the progress log warns, naming the
table and the count; an account without `PROCESS` cannot read the count, so it is not warned. At the limit the next change runs `INPLACE, LOCK=NONE`, which rebuilds the table and resets the
count; the log says so.

MySQL and MariaDB do not roll DDL back, so a `Require` refusal stops the deploy at that statement, with the changes
before it in place. Full-text indexes, keys and foreign keys run as before, outside `OnlineApply`; on MariaDB 10.4 and
later, a full-text index added to a table that already has rows is built by copying the table, which blocks writes
while it runs. `OnlineApplyMaxDuration` does not apply.

## System-versioned tables (MariaDB)

MariaDB can keep a table's own history: every update leaves the superseded row behind, queryable
through `FOR SYSTEM_TIME`. SchemaSmith reads that state and round-trips it.

```json
{
  "Name": "`Account`",
  "IsSystemVersioned": true,
  "Columns": [ ... ]
}
```

`IsSystemVersioned` is detected from the table's catalog type, which is the only signal that answers
for **both** ways of writing one — whether you declare the period columns yourself or let the engine
keep them hidden. Those engine-owned row-start and row-end columns are deliberately left out of the
extracted package: the engine maintains them, and a package that listed them would have SchemaSmith
trying to manage columns that are not yours to manage.

> **MariaDB only, and not an omission elsewhere.** MySQL has no system versioning at any version, so
> the property does not exist in a MySQL package or its editor schema. SQL Server's equivalent is its
> temporal-table support, which is configured separately.

### SystemVersioningAlterHistory

Changing a column on a system-versioned table is not an ordinary alter. MariaDB refuses it outright
unless `@@system_versioning_alter_history` is `KEEP` — and `KEEP` does not simply permit the change,
it applies the change to **the stored history as well**. Rows that were recorded years ago are
rewritten into the new shape, so the history stops being a record of what the table actually looked
like at the time.

That is a decision about your data retention, not a detail of syntax, so SchemaSmith will not make it
for you.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `SystemVersioningAlterHistory` in `SchemaQuench.settings.json` (or the `SmithySettings_SystemVersioningAlterHistory` environment variable, or `--SystemVersioningAlterHistory=KEEP` on the command line) | _unset_ |

| Setting | Effect |
|---|---|
| _unset_ (default) | The engine refuses the column change, exactly as it does today. |
| `KEEP` | The change proceeds and the stored history is rewritten to match. |

```json
// SchemaQuench.settings.json — an environment setting, not a package property
{
  "SystemVersioningAlterHistory": "KEEP"
}
```

> **Note:** this is an environment setting only. It has no product, template or table tier, so it does
> not belong in `Product.json`, `Template.json`, or a table's `.json` — the surrounding examples in this
> section are table JSON, and this one is not. Since v2.6.0 the generated `.json-schemas` reject it as an
> unexpected property, so putting it in a package fails `--Validate` with `SS-JSON-001` and exit `2`.

**A unique key is refused the same way.** MariaDB will not add a `UNIQUE` index or unique constraint to a
system-versioned table unless `KEEP` is set. A table created in the same deploy has no history to rewrite, so
SchemaSmith sets `KEEP` around that table's index work and restores your session afterwards: a package with
`IsSystemVersioned: true` and a unique key deploys fresh without the setting. Adding a unique key to a versioned
table that already exists still needs it, and the deploy says so, naming the table.

Leaving it unset costs nothing on a healthy deploy: the refusal only fires when a change genuinely
requires rewriting history, never on a re-deploy where the table already matches its definition. If
you do not want the history rewritten, the alternative is to drop system versioning, make the change,
and re-enable it — accepting the gap deliberately rather than discovering it later.

### Application-time periods

A period names a pair of columns that describe the interval a row is valid **for** — the dates a price
applied, or an assignment ran. That is a different question from system versioning, which records when
a row was *stored*. A table can declare both, and the values in an application-time period are the
application's to set.

```json
{
  "Name": "`Rate`",
  "Periods": [
    { "Name": "Validity", "StartColumn": "ValidFrom", "EndColumn": "ValidTo" }
  ]
}
```

> **Extraction has a version blind spot — and it is not the version you would expect.** Periods work
> from MariaDB **10.4.3**, but the catalog that reports them only arrives in **11.4**. Extracting from
> anything in between returns no periods even where the table plainly has them, so a package
> round-tripped through such a server loses them. Deploying a declared period to those versions works
> normally; only the read is blind. If you extract from MariaDB below 11.4, check your periods survived.

The `SYSTEM_TIME` period is not listed here. MariaDB reports it alongside application periods, but the
table already declares that state through `IsSystemVersioned` — carrying it in both places would let a
package contradict itself.

A unique key or primary key can be declared over the period: name it last in `IndexColumns` and set
`WithoutOverlaps: true` on the index (MariaDB 10.5.3+), and rows with the same values in the other key parts
may not have overlapping periods. See [MySQL index extras](table-json.md#mysql-index-extras).

#### DropPeriodsRemovedFromProduct

A period on the table that the package no longer declares is only removed if you ask for it.

| Setting | Effect |
|---|---|
| _unset_ (default) | The period stays, even though the package does not mention it. |
| `true` | The period is dropped. |

**This defaults to off, unlike most of the `Drop…RemovedFromProduct` family, and the reason matters.** A package
that has no `Periods` entry is not necessarily saying "this table has no period" — it may simply never
have been able to say otherwise. Packages written before periods were supported have no such entry, and
neither does one extracted from MariaDB 10.4.3–11.3, where the server cannot report periods at all.
Defaulting to drop would delete a period on the strength of a silence that means nothing.

Turn it on when your package is genuinely the authority on the table's periods. It can also be set on a
single table, which overrides the environment setting for that table alone.

> **Dropping a period does not touch your data.** The columns it spanned, and everything in them,
> remain. What is removed is the period itself and the check constraint MariaDB uses to enforce it.

---

## DropColumnsRemovedFromProduct

Controls whether SchemaQuench drops columns that exist in the database but no longer appear in the table JSON. Four tiers compose to produce the effective value, resolved environment → product → template → table.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropColumnsRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropColumnsRemovedFromProduct` environment variable) | `true` |
| Product | `DropColumnsRemovedFromProduct` in `Product.json` | (inherit) |
| Template | `DropColumnsRemovedFromProduct` in `Template.json` | (inherit) |
| Table | `DropColumnsRemovedFromProduct` in a table's `.json` file | (inherit) |

A `false` at any tier is sticky — it locks the effective value to `false` for all lower tiers and cannot be re-enabled by a more-specific setting. Absent inherits from the tier above. A `true` at a lower tier overrides an inherited `true` but never an ancestor's explicit `false`. The table tier can only tighten (set its own `false` to protect its columns); a table `true` cannot re-enable column drops that a higher tier suppressed.

```json
// SchemaQuench.settings.json — suppress column drops for all products in this environment
{ "DropColumnsRemovedFromProduct": false }
```

```json
// Product.json — package declares its columns must never be auto-dropped
{ "DropColumnsRemovedFromProduct": false }
```

```json
// Template.json — suppress column drops for this template only
{ "DropColumnsRemovedFromProduct": false }
```

```json
// Tables/dbo.AuditLog.json — protect this table's columns regardless of higher-tier settings
{ "Name": "AuditLog", "DropColumnsRemovedFromProduct": false }
```

> **Note:** All tiers absent preserves existing behavior — if you haven't set any, column-drop-by-absence works exactly as it always has (default `true`).

Before this setting existed, the only way to suppress column-drop-by-absence was to disable the entire table-update phase (`UpdateTables: false`), which also prevents column additions, type changes, and everything else the table quench does. `DropColumnsRemovedFromProduct` gives you a narrower knob.

**Cross-engine.** Identical behavior on SQL Server, PostgreSQL, MySQL, and MariaDB. The `DropColumnsRemovedFromProduct` column in the parsed-JSON temp tables lets the per-engine `ModifiedTableQuench` procedure apply the table-tier override alongside the resolved env/product/template value — both must permit the drop before SchemaQuench removes a column.

**A foreign key in another database.** On MySQL and MariaDB, a removed column that such a key references stops the deploy, as [a removed table does](#droptablesremovedfromproduct).

**Environment guidance:**

- **CI and local dev** -- `true`. Detect and exercise column removals alongside the rest of schema reconciliation.
- **Test/staging** -- `true`. Same rationale — staging should mirror production intent, including column drops.
- **Production** -- Consider `false` at the environment level for teams that prefer explicit migration scripts to govern column removal. Dropping a column is a hard, data-losing operation and may break dependent queries or code that the deployment tool can't see.

**The rollback-friendly column removal pattern:**
1. Remove the column from the table JSON.
2. Keep `DropColumnsRemovedFromProduct: false` in the production config (or on the table).
3. Write a migration script that archives or clears the column's data, then issues the `ALTER TABLE … DROP COLUMN` explicitly.
4. Once the script has run in production, remove the table-level or environment-level override.

---

## DropForeignKeysRemovedFromProduct

Controls whether SchemaQuench drops foreign keys that exist in the database but no longer appear in the table JSON. Four tiers compose to produce the effective value, resolved environment → product → template → table.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropForeignKeysRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropForeignKeysRemovedFromProduct` environment variable) | `true` |
| Product | `DropForeignKeysRemovedFromProduct` in `Product.json` | (inherit) |
| Template | `DropForeignKeysRemovedFromProduct` in `Template.json` | (inherit) |
| Table | `DropForeignKeysRemovedFromProduct` in a table's `.json` file | (inherit) |

Same explicit-false-sticky semantics as the other drop-control flags: a `false` at any tier locks the effective value for all lower tiers, and a table can tighten to `false` but never re-enable a higher-tier suppression.

**Only by-absence removal is gated.** A *modified* foreign key — one whose name still appears in the product but whose definition changed (columns, referenced table/columns, or `ON DELETE` / `ON UPDATE` action) — is always dropped and recreated so the new definition takes effect, regardless of this flag. The flag governs only the case where a foreign key has been removed from the product entirely.

**Cross-engine.** Identical behavior on SQL Server, PostgreSQL, MySQL, and MariaDB: a foreign key on a table the package declares is dropped when the package does not declare it, whether a deploy or a person created it, and a table the package does not declare keeps its keys. On MySQL and MariaDB this flag also closes a gap: foreign-key cleanup previously required enabling `DropUnknownIndexes`, but is now governed solely by `DropForeignKeysRemovedFromProduct`, matching the other engines.

**The key goes before the data.** A removed key is dropped with the table changes, ahead of [table data delivery](schemaquench.md#table-data-delivery), so one deploy can take out a foreign key and the row it references. If a later step of that deploy fails, the key stays off; the next deploy goes on from there. A *modified* key is different on MySQL and MariaDB: its old form stays until the delivery is done, so a row that only the new form lets go is refused, and nothing of that delivery is stored. Deploy the changed key first, then the data.

**PostgreSQL 18: a temporal foreign key stays.** A package cannot declare a key that uses `PERIOD`, so its absence is not a removal. The deploy keeps the key whatever this flag says, and logs a line that names it.

> **Note:** All tiers absent preserves existing behavior (default `true`).

---

## DropCheckConstraintsRemovedFromProduct

Controls whether SchemaQuench drops CHECK constraints that exist in the database but no longer appear in the table JSON. Four tiers compose to produce the effective value, resolved environment → product → template → table.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropCheckConstraintsRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropCheckConstraintsRemovedFromProduct` environment variable) | `true` |
| Product | `DropCheckConstraintsRemovedFromProduct` in `Product.json` | (inherit) |
| Template | `DropCheckConstraintsRemovedFromProduct` in `Template.json` | (inherit) |
| Table | `DropCheckConstraintsRemovedFromProduct` in a table's `.json` file | (inherit) |

Same explicit-false-sticky semantics as the other drop-control flags: a `false` at any tier locks the effective value for all lower tiers, and a table can tighten to `false` but never re-enable a higher-tier suppression.

**Checks the package does not declare; modified checks always reconcile.** This flag governs a table's checks that are missing from the `CheckConstraints` array, and a column's own check where the column has no `CheckExpression`. A second, named check on a column with a `CheckExpression` is governed by it too. Only by-absence removal is gated: a check whose expression merely changed is always dropped and recreated so the new expression takes effect.

**Cross-engine — closes a normalization gap.** Previously only PostgreSQL dropped an orphaned table-level check by absence; SQL Server, MySQL, and MariaDB dropped a check only as a side effect of dropping its column, leaving a removed check in place. With this flag (default on), all four engines now reconcile orphaned table-level checks identically.

**MariaDB: a column's own check is kept with the column.** MariaDB stores such a check in the column's definition, and a statement that restates the column without it removes it. With the flag off, the deploy restates the check when it changes, renames or rebuilds the column. Three limits:

- Before 10.2.22 the server cannot say what the check is, so the deploy refuses to change or rename the column.
- MariaDB 10.2 refuses a check on a generated column, so there a column with a kept check cannot become generated.
- After a `RENAME COLUMN` by hand (10.5 and later) the server lists the check under the old name and does not say whose it is. If another column the check reads declares a `CheckExpression`, the check is not restated when its column changes, and the log names it.

**SQL Server: a kept check goes through a column change.** SQL Server refuses to alter a column that a check uses, so the deploy drops the check, alters the column and adds the check back. With the flag off that covers a check the package does not declare, which comes back disabled or untrusted if it was.

> **Note:** All tiers absent preserves existing behavior (default `true`).

---

## DropExcludeConstraintsRemovedFromProduct

Controls whether SchemaQuench drops EXCLUDE constraints that exist in the database but no longer appear in the table JSON. EXCLUDE constraints are a **PostgreSQL** feature, so this flag belongs in a PostgreSQL package. Four tiers compose to produce the effective value, resolved environment → product → template → table.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropExcludeConstraintsRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropExcludeConstraintsRemovedFromProduct` environment variable) | `true` |
| Product | `DropExcludeConstraintsRemovedFromProduct` in `Product.json` — **PostgreSQL packages only** | (inherit) |
| Template | `DropExcludeConstraintsRemovedFromProduct` in `Template.json` — **PostgreSQL packages only** | (inherit) |
| Table | `DropExcludeConstraintsRemovedFromProduct` in a table's `.json` file — **PostgreSQL packages only** | (inherit) |

> **Warning:** since v2.6.0 the generated `.json-schemas` are filtered per engine, and the SQL Server, MySQL
> and MariaDB `products.*` / `templates.*` schemas no longer carry this property. Leaving it in a
> non-PostgreSQL `Product.json` or `Template.json` is no longer harmless: `--Validate` reports it as an
> unexpected property (`SS-JSON-001`, Error) and exits `2`, which fails a CI gate. Deployment itself is
> unaffected — the package still loads — so this bites validation, not a running deploy. Delete the
> property from those packages; it never did anything on those engines. The environment tier lives in the
> settings file, which these package schemas do not cover, so it is unaffected at every tier.
>
> **Changed again in v2.7.0: the table tier now matches.** It previously carried the property on all four
> engines, merely annotated `PostgreSQL only`, so the same setting was an `SS-JSON-001` error at the
> product and template tiers and silently accepted-and-ignored at the table tier. Authoring it in a
> SQL Server, MySQL or MariaDB **table** file now fails `--Validate` too. Delete it there as well —
> nothing is lost, it never had an effect on those engines.

Same explicit-false-sticky semantics as the other drop-control flags; only by-absence removal is gated (a modified exclude constraint still reconciles).

> **Note:** All tiers absent preserves existing behavior (default `true`).

---

## DropStatisticsRemovedFromProduct

Controls whether SchemaQuench drops user-created statistics objects that exist in the database but no longer appear in the table JSON. Applies to **SQL Server and PostgreSQL** (MySQL and MariaDB have no separate statistics objects). Four tiers compose to produce the effective value, resolved environment → product → template → table.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropStatisticsRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropStatisticsRemovedFromProduct` environment variable) | `true` |
| Product | `DropStatisticsRemovedFromProduct` in `Product.json` — **SQL Server and PostgreSQL packages only** | (inherit) |
| Template | `DropStatisticsRemovedFromProduct` in `Template.json` — **SQL Server and PostgreSQL packages only** | (inherit) |
| Table | `DropStatisticsRemovedFromProduct` in a table's `.json` file — **SQL Server and PostgreSQL packages only** | (inherit) |

> **Warning:** the generated `.json-schemas` are filtered per engine, and the MySQL and MariaDB schemas do
> not carry this property at any package tier. Leaving it in a MySQL or MariaDB `Product.json`,
> `Template.json` or table file is not harmless: `--Validate` reports it as an unexpected property
> (`SS-JSON-001`, Error) and exits `2`, which fails a CI gate. Deployment itself is unaffected — the
> package still loads — so this bites validation, not a running deploy. Delete the property from those
> packages; it never did anything there, because neither engine has a separate statistics object to drop.
> The product and template tiers were filtered in v2.6.0 and **the table tier in v2.7.0**, so a MySQL or
> MariaDB package that validated clean before may report it now. The environment tier lives in the
> settings file, which these package schemas do not cover, and is unaffected.

Same explicit-false-sticky semantics as the other drop-control flags; only by-absence removal is gated (a modified statistics object still reconciles), and auto-created statistics are never touched. With the flag on, SQL Server now drops orphaned user-created statistics by absence, matching PostgreSQL. With it off, an undeclared statistics object that SQL Server makes the deploy drop to change a column is created again after the change.

> **Note:** All tiers absent preserves existing behavior (default `true`).

---

## DropIndexesRemovedFromProduct

Controls whether SchemaQuench drops a **product-owned** index (one SchemaSmith created and tracks) that no longer appears in the table JSON. Distinct from [DropUnknownIndexes](#dropunknownindexes), which targets out-of-band indexes SchemaSmith never managed. Four tiers compose to produce the effective value, resolved environment → product → template → table.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropIndexesRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropIndexesRemovedFromProduct` environment variable) | `true` |
| Product | `DropIndexesRemovedFromProduct` in `Product.json` | (inherit) |
| Template | `DropIndexesRemovedFromProduct` in `Template.json` | (inherit) |
| Table | `DropIndexesRemovedFromProduct` in a table's `.json` file | (inherit) |

Same explicit-false-sticky semantics as the other drop-control flags; a primary key is never dropped by this path. All four engines gate the removed-from-product index drop directly through this flag — MySQL and MariaDB previously coupled it to `DropUnknownIndexes` and are now at parity with SQL Server and PostgreSQL (a product-owned index removed from the definition drops by default).

> **Note:** All tiers absent preserves existing behavior (default `true`).

---

## DropViewsRemovedFromProduct

Controls whether SchemaQuench drops an **indexed view (SQL Server)** or **materialized view (PostgreSQL)** that its template deployed and no longer declares. Views are declared per template, so the pass runs for a template that still declares at least one view. MySQL and MariaDB have neither kind. Three tiers compose to produce the effective value, resolved environment → product → template.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropViewsRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropViewsRemovedFromProduct` environment variable) | `true` |
| Product | `DropViewsRemovedFromProduct` in `Product.json` — **SQL Server and PostgreSQL packages only** | (inherit) |
| Template | `DropViewsRemovedFromProduct` in `Template.json` — **SQL Server and PostgreSQL packages only** | (inherit) |

Same explicit-false-sticky semantics as the other drop-control flags. Only removal by absence is gated: a declared view whose definition changed is still dropped and created again. With the flag off, a view the template no longer declares stays, with its indexes and the permissions on it, and the log names it. An index removed from a view the template still declares follows [DropIndexesRemovedFromProduct](#dropindexesremovedfromproduct), as an index removed from a table does, and one made by hand follows [DropUnknownIndexes](#dropunknownindexes). A [SchemaShears](schemashears.md#drop-suppression) patch sets this flag `false` unless `--AllowDrops` names `Views`, and [`PreventDrop`](#preventdrop) turns it off for the whole run.

> **Note:** All tiers absent preserves existing behavior (default `true`).

---

## DropUnknownIndexes

Controls whether SchemaQuench drops indexes on managed tables that aren't defined in the schema package — *out-of-band* indexes SchemaSmith never created (distinct from [DropIndexesRemovedFromProduct](#dropindexesremovedfromproduct), which handles product-owned indexes removed from the definition). Three tiers compose to produce the effective value, resolved environment → product → template. Identical on all four engines — MySQL and MariaDB previously never dropped an out-of-band index and are now at parity with SQL Server and PostgreSQL.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropUnknownIndexes` in `SchemaQuench.settings.json` (or `SmithySettings_DropUnknownIndexes` environment variable) | `false` |
| Product | `DropUnknownIndexes` in `Product.json` | (inherit) |
| Template | `DropUnknownIndexes` in `Template.json` | (inherit) |

A `false` at any tier is sticky — it locks the effective value to `false` for all lower tiers and cannot be re-enabled by a more-specific setting. Absent inherits from the tier above. A `true` at a lower tier overrides an inherited `true` (or default `false`) but never an ancestor's explicit `false`.

The indexes of a declared indexed view (SQL Server) or materialized view (PostgreSQL) follow the same two settings. When the view is dropped and created again because its definition changed, or an indexed view's clustered index changes, an index the settings keep is made again as it was. If the view no longer returns a column of it, the index is gone, and a warning and the deployment summary name it; the warning gives the engine's reason.

On SQL Server, an index of a kind a package cannot declare (vector) is never dropped as unknown: nothing could put it back. A spatial index can be declared, in [`SpatialIndexes`](table-json.md#spatial-indexes-sql-server), a selective XML index in [`XmlIndexes`](table-json.md#selective-xml-indexes), and a JSON index in [`JsonIndexes`](table-json.md#json-indexes-sql-server), so one the package does not declare is unknown like any other index.

A deploy never drops a foreign key it will not re-create to make way for an index change. An index a foreign key needs is kept as it is when the key is outside the package (a full deploy) or when the template is index-only (which never touches foreign keys). This applies to an unknown index, a removed one and a changed one. The kept index is reported as a warning on every engine (naming the key that holds it on SQL Server and PostgreSQL, and the index on MySQL and MariaDB), so a pipeline that treats a declared change the deploy did not apply as a failure can use `--ExitNonZeroOnWarning`. The one exception is an index MySQL or MariaDB made for a foreign key on its own: the package never declared it, so keeping it is reported as information, not a warning. A later deploy drops or changes the index once no key needs it. When the key an index is named after moves to other columns while another key uses the index, the index is renamed, to that other key's name or to `<key>_kept`, and stays.

```json
// SchemaQuench.settings.json — suppress index drops for all products in this environment
{ "DropUnknownIndexes": false }
```

```json
// SchemaQuench.settings.json — enable index drops for all products in this environment
{ "DropUnknownIndexes": true }
```

> **Note:** Default `false` at all tiers preserves existing behavior — if you haven't set any tier, index-drop-by-absence is off, consistent with prior releases. The environment tier adds an opt-in or opt-out guardrail without changing the per-package default.

For package-side configuration and adoption guidance, see [DropUnknownIndexes](schema-packages.md#properties) in the Schema Packages reference.

---

## DropEventsRemovedFromProduct

Controls whether SchemaQuench drops a scheduled event that exists on the server but no longer appears in the package. Scheduled events are a **MySQL and MariaDB** feature. Unlike the rest of the `Drop…RemovedFromProduct` family, this one has a single tier: an event is a template-scoped object, so there is no per-table or per-object level for it to cascade from.

| Scope | Where to set | Default |
|---|---|---|
| Environment | `DropEventsRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropEventsRemovedFromProduct` environment variable) | `false` |

It defaults to off for the same reason `DropPeriodsRemovedFromProduct` does: a package with no `Events` entry is not necessarily saying "this database has no events" — it may simply predate declared events. Removal also reaches only events SchemaSmith created; one made by hand, or by a scripted `Events/` file, is never touched. It goes by the product, not by the template: an event stays while any template of the product declares it in that database, including a template that `Target:Templates` leaves out of the run. When a template's databases cannot be listed, the other templates keep its events in every database they deploy to, and the run warns of it. Under the no-drop protection tier ([`PreventDrop`](#preventdrop) set for the environment) the flag is forced off, as the other covered drop-by-absence passes are.

> **Note:** this is an environment setting only. `DropEventsRemovedFromProduct` is not a package property and appears in no generated `.json-schemas` file, so leaving it in a `Product.json` stops the deploy before it connects, and leaving it in a `Template.json` stops the deploy when it reads that template, after it has connected and before it changes the database, in both cases as an unexpected property; `--Validate` reports either as `SS-JSON-001` (Error) and exits `2`. Set it in `SchemaQuench.settings.json` or as `SmithySettings_DropEventsRemovedFromProduct`.

For the package side of declared events, see [Scheduled Event JSON Format](declared-objects.md#scheduled-event-json-format-mysql--mariadb) in the Schema Packages reference.

---

## Related Documentation

- [SchemaQuench Reference](schemaquench.md) -- Deployment engine settings and behavior
- [SchemaTongs Reference](schematongs.md) -- Schema extraction settings
- [DataTongs Reference](datatongs.md) -- Data extraction settings
- [Script Tokens Reference](script-tokens.md) -- Token replacement via ScriptTokens config
- [CI/CD Integration](../guide/07-cicd-integration.md#configuration-via-environment-variables) -- Practical guide to environment variable configuration in pipelines
