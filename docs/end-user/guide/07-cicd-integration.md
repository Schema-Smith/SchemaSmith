# CI/CD Integration

SchemaSmith tools are self-contained executables. No SDK to install. No runtime to configure. No package manager plugins to maintain. Drop them into any pipeline and your database deployments become as automated as your application builds. One binary, a handful of environment variables, and your schema changes flow from pull request to production without anyone writing a deployment script.

This works identically whether you're deploying to **SQL Server**, **PostgreSQL**, **MySQL**, or **MariaDB** -- the `Platform` value on `Product.json` tells SchemaQuench which adapter to use, and your pipeline YAML stays the same.

## The build and deploy model

SchemaSmith separates schema management into two clean stages that map directly to how CI/CD pipelines already work.

**Build: package your schema into a versioned artifact.** Your schema package -- `Product.json`, templates, table definitions, scripts -- is already a directory structure in source control. Zip it, tag a release, publish it to an artifact store. The package is the artifact. No compilation step, no transformation, no intermediate format.

**Deploy: point SchemaQuench at the artifact and run it.** SchemaQuench reads everything it needs from the schema package and the environment. Set the target server, credentials, and package path via environment variables, then execute. One command. Done.

SchemaQuench reads directly from zip files -- no extraction step needed. Build the artifact once, store it in your artifact repository, and deploy the same artifact to dev, staging, and production. The only thing that changes between environments is the configuration injected through environment variables. Same artifact, every environment, every time.

## Configuration via environment variables

Every SchemaSmith setting can be injected through environment variables, making the tools pipeline-native from the start. The convention is straightforward: prefix with `SmithySettings_` and use double underscores (`__`) to represent nesting in the configuration hierarchy.

| Setting path | Environment variable |
|---|---|
| `Target:Server` | `SmithySettings_Target__Server` |
| `Target:User` | `SmithySettings_Target__User` |
| `Target:Password` | `SmithySettings_Target__Password` |
| `Target:SecondaryServers` | `SmithySettings_Target__SecondaryServers` |
| `SchemaPackagePath` | `SmithySettings_SchemaPackagePath` |
| `WhatIfONLY` | `SmithySettings_WhatIfONLY` |
| `ScriptTokens:ReportingDB` | `SmithySettings_ScriptTokens__ReportingDB` |

No secrets in config files. Every sensitive value -- server addresses, credentials, tokens that vary by environment -- injected at runtime by your pipeline's secret management system. The settings file in your repository holds only development defaults; production configuration lives where it belongs, in your CI/CD platform's secret store.

For the full mapping rules, precedence chain, and every available setting, see the [Configuration Reference](../reference/configuration.md#environment-variables).

## Pipeline examples

The examples below show complete, working pipelines for four major CI/CD platforms. Each one checks out the schema package, injects credentials from the platform's secret store, and runs SchemaQuench. That's the entire deployment.

### GitHub Actions

```yaml
name: Deploy Database Schema

on:
  push:
    branches: [main]
  workflow_dispatch:

jobs:
  deploy:
    runs-on: self-hosted
    steps:
      - name: Checkout schema package
        uses: actions/checkout@v5

      - name: Deploy Schema
        env:
          SmithySettings_SchemaPackagePath: ${{ github.workspace }}
          SmithySettings_Target__Server: ${{ secrets.DB_SERVER }}
          SmithySettings_Target__User: ${{ secrets.DB_USER }}
          SmithySettings_Target__Password: ${{ secrets.DB_PASSWORD }}
        run: schemaquench
```

This uses a self-hosted runner with SchemaQuench pre-installed. Credentials flow from GitHub Repository Secrets -- never stored in the workflow file, never printed in logs. The `workflow_dispatch` trigger lets you run deployments manually when needed. Nothing in this YAML is platform-specific -- the same workflow deploys a SQL Server, PostgreSQL, MySQL, or MariaDB package.

### First-party composite action: SchemaSmith Deploy

SchemaSmith ships a composite action, listed on the
[GitHub Marketplace](https://github.com/marketplace/actions/schemasmith-deploy) --
`uses: Schema-Smith/schemasmith-deploy@vYYYY.MM.N`
(replace with a release tag such as `v2026.12.0` -- releases are numbered by the year
and month they ship, then the release within that month; pinning the tag pins both the
action and the CLI version it runs, or set the `version` input explicitly). It fetches the matching
self-contained binary for the runner OS at run time -- no runtime install, and no
self-hosted runner with SchemaQuench pre-installed required. Modes: `deploy`,
`whatif`, `drift`, `validate`, `test-connection`, `preview-targets`; connection inputs
pass the password via env, never on the command line; outputs include
`exit-code`, `log-dir`, `summary-path` and `summary-json-path`.

**Inputs.** Every input is optional and is passed as text.

| Input | Default | Meaning |
|---|---|---|
| `version` | the action's tag | The SchemaSmith release to run, written as its tag (`v2026.12.0`) or `latest`. Left blank, the action uses the tag it was pinned to; pinned to anything else (`@main`, a commit), it uses the latest release. |
| `mode` | `deploy` | `deploy`, `whatif`, `drift`, `validate`, `test-connection` or `preview-targets`. Any other value fails the step. |
| `product-path` | `.` | The schema package: the folder that holds `Product.json`, or a zip of it. The step fails if the path does not exist. |
| `server` | _(blank)_ | The target server. Required in every mode except `validate`. |
| `user` | _(blank)_ | The target login. Blank means Windows authentication on SQL Server. |
| `password` | _(blank)_ | The login's password. It reaches SchemaQuench as an environment variable, never on the command line. |
| `step-summary` | `true` | Writes the deployment summary to the job's page. `false` turns it off. |
| `pr-comment` | `false` | `true` posts the summary on the pull request and updates that comment on later runs. Needs `permissions: pull-requests: write`, and does nothing on a run that is not for a pull request. |
| `extra-args` | _(blank)_ | Further SchemaQuench switches, as `--Key=value` separated by spaces: `--Target:Port=5432`, `--Target:ConnectionProperties:TrustServerCertificate=True`, `--MaxThreads=4`. |

`extra-args` is split on spaces, so a value that contains one cannot go through it. Set that setting as a `SmithySettings_` environment variable on the step or the job instead -- the action passes the environment through to SchemaQuench.

**Outputs.**

| Output | Meaning |
|---|---|
| `exit-code` | SchemaQuench's exit code: `0` success; `1` finished with something not applied; `2` failed; `3` unexpected error; `4` logs could not be archived; `5` drift found. The step ends with the same code, so any non-zero code fails it. |
| `log-dir` | The folder that holds the run's logs and summary, under the runner's temp directory. |
| `summary-path` | The path of `SchemaQuench - Summary.md`; empty when the run wrote none. |
| `summary-json-path` | The path of `SchemaQuench - Summary.json`; empty when the run wrote none. |

`deploy`, `whatif` and `drift` write the summary. Read an output from a later step as `${{ steps.<id>.outputs.exit-code }}`, where `<id>` is the `id` you gave the action's step.

The run reports itself on the workflow run with no extra steps:

- **Job summary.** The deployment summary appears on the job's page (turn it off with `step-summary: false`).
- **Annotations.** Each failed target is an error annotation, placed on the failing script when it is in the repository, so it shows on that file in the pull request. Drift, features the target could not take, and changes the destructive-change policy refused are warnings. GitHub shows ten of each per step; the rest are in the summary.
- **Pull-request comment.** With `pr-comment: true` on a pull request, the summary is posted as a comment and the same comment is updated on later runs. A `WhatIf` run's comment names each object it would create, change or drop, so the review covers the database change along with the code. The workflow needs `permissions: pull-requests: write`; a pull request from a fork cannot have it, and then the run notes that and carries on.

On a self-hosted runner, the annotations and the comment need `jq`, which GitHub-hosted runners already have; without it the run still deploys, and a notice says what was skipped. On Windows the action runs in Git Bash, so a Windows runner needs Git for Windows.

`mode: drift` runs a [drift check](../reference/schemaquench.md#drift-checks) and fails the step with exit code `5` when a target has drifted; add `continue-on-error: true` to report drift without failing the job.

**A complete workflow.** One file covers the three jobs most teams want: validate and preview on a pull request, deploy on a merge to `main`, and check for drift on a schedule. Save it as `.github/workflows/schema.yml`, change `./schema` to your package folder, and replace the tag with the release you run.

```yaml
name: Database schema

on:
  pull_request:
    branches: [main]
    paths:
      - 'schema/**'
  push:
    branches: [main]
    paths:
      - 'schema/**'
  schedule:
    - cron: '0 6 * * *'        # every day at 06:00 UTC

permissions:
  contents: read

jobs:
  review:
    if: github.event_name == 'pull_request'
    runs-on: ubuntu-latest
    permissions:
      contents: read
      pull-requests: write     # lets the preview be posted on the pull request
    steps:
      - uses: actions/checkout@v5

      - name: Validate the package
        uses: Schema-Smith/schemasmith-deploy@v2026.12.0
        with:
          mode: validate
          product-path: ./schema

      - name: Preview the change
        uses: Schema-Smith/schemasmith-deploy@v2026.12.0
        with:
          mode: whatif
          product-path: ./schema
          server: ${{ secrets.DB_SERVER }}
          user: ${{ secrets.DB_USER }}
          password: ${{ secrets.DB_PASSWORD }}
          pr-comment: true

  deploy:
    if: github.event_name == 'push'
    runs-on: ubuntu-latest
    environment: production    # add required reviewers to this environment to gate the deploy
    steps:
      - uses: actions/checkout@v5

      - name: Deploy
        id: deploy
        uses: Schema-Smith/schemasmith-deploy@v2026.12.0
        with:
          mode: deploy
          product-path: ./schema
          server: ${{ secrets.DB_SERVER }}
          user: ${{ secrets.DB_USER }}
          password: ${{ secrets.DB_PASSWORD }}

      - name: Keep the deployment summary
        if: always() && steps.deploy.outputs.summary-json-path != ''
        uses: actions/upload-artifact@v7
        with:
          name: deployment-summary
          path: |
            ${{ steps.deploy.outputs.summary-path }}
            ${{ steps.deploy.outputs.summary-json-path }}

  drift:
    if: github.event_name == 'schedule'
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v5

      - name: Check for drift
        uses: Schema-Smith/schemasmith-deploy@v2026.12.0
        with:
          mode: drift
          product-path: ./schema
          server: ${{ secrets.DB_SERVER }}
          user: ${{ secrets.DB_USER }}
          password: ${{ secrets.DB_PASSWORD }}
```

Create three secrets -- `DB_SERVER`, `DB_USER` and `DB_PASSWORD` -- in the repository, or in the `production` environment so only the gated job can read the production login. Then fit the workflow to your setup:

- **Reach the database.** A GitHub-hosted runner connects from GitHub's network. If the server is not reachable from there, change `runs-on` to `self-hosted`.
- **Port and certificate.** A server on a non-default port takes `extra-args: --Target:Port=5432`. A SQL Server with a self-signed certificate takes `extra-args: --Target:ConnectionProperties:TrustServerCertificate=True`.
- **What the preview hits.** `mode: whatif` previews against the server the secrets name. It changes none of your objects, but it installs SchemaSmith's helper objects there, so the login needs the same rights as a deploy.
- **Forks.** A pull request from a fork gets no secrets, so the preview step fails for lack of a server. Validation still runs.
- **MySQL and MariaDB.** A drift check there needs one of two settings; see [Drift check](#drift-check) below.
- **Report, don't fail.** The drift job fails with exit code `5` when a target has drifted. Add `continue-on-error: true` to that step to record the drift without a red run.

### Jenkins

```groovy
pipeline {
    agent any

    environment {
        SmithySettings_SchemaPackagePath = '/opt/artifacts/product-definition.zip'
        SmithySettings_Target__Server    = credentials('db-server')
        SmithySettings_Target__User      = credentials('db-user')
        SmithySettings_Target__Password  = credentials('db-password')
    }

    stages {
        stage('Deploy Schema') {
            steps {
                sh 'schemaquench'
            }
        }
    }
}
```

Jenkins injects credentials through the Credentials Plugin. Notice the package path points to a zip file -- SchemaQuench reads directly from zip archives, so there's no extraction step. Build a zip artifact upstream, pass the path, and deploy.

### GitLab CI

```yaml
stages:
  - deploy

deploy-schema:
  stage: deploy
  tags:
    - schemasmith
  variables:
    SmithySettings_SchemaPackagePath: $CI_PROJECT_DIR
    SmithySettings_Target__Server: $DB_SERVER
    SmithySettings_Target__User: $DB_USER
    SmithySettings_Target__Password: $DB_PASSWORD
  script:
    - schemaquench
  only:
    - main
  environment:
    name: production
```

Credentials are stored as CI/CD Variables in the project settings with the masked flag enabled -- GitLab redacts them from job logs automatically. The `tags` field routes the job to a runner where SchemaQuench is installed.

### Azure DevOps

```yaml
trigger:
  - main

pool:
  name: 'SchemaSmith'

steps:
  - checkout: self

  - script: schemaquench
    displayName: 'Deploy Schema'
    env:
      SmithySettings_SchemaPackagePath: $(Build.SourcesDirectory)
      SmithySettings_Target__Server: $(DB_SERVER)
      SmithySettings_Target__User: $(DB_USER)
      SmithySettings_Target__Password: $(DB_PASSWORD)
```

Credentials are stored in Variable Groups or Azure Key Vault and linked to the pipeline. The named agent pool `SchemaSmith` ensures the job runs on an agent with SchemaQuench installed.

To show the deployment summary on the run's page, add a step after the deploy that runs `echo "##vso[task.uploadsummary]$(Build.SourcesDirectory)/SchemaQuench - Summary.md"` (point it at the folder `--LogPath` writes to). On GitLab, keep the summary with the job by listing `SchemaQuench - Summary.md` and `SchemaQuench - Summary.json` under `artifacts: paths`.

### Runner and agent requirements

All four examples assume SchemaQuench is pre-installed on the runner or agent. SchemaSmith tools are self-contained executables with no dependencies -- copy the binary to the runner, add it to the PATH, and every pipeline on that runner can use it. No package restore, no SDK installation, no version management in the pipeline itself.

The same pattern works for any CLI-capable CI system — TeamCity, CircleCI, Bamboo, Buildkite, Concourse, Octopus Deploy, Harness, and others. Install SchemaQuench on the agent, set the credential environment variables from your CI's secret store, and invoke `schemaquench` from a script step. Nothing in the integration is platform-specific to the four examples above.

## Pre-flight readiness checks

Before a deployment run opens a single connection in anger, you can confirm the package and the environment are actually ready for it. A family of read-only switches run targeted diagnostics and exit without deploying anything -- so a pipeline can fail fast on a broken package, a bad connection string, an unpropagated firewall rule, a below-floor server, or a target roster that resolved to the wrong set, long before the deploy window opens.

**`--Validate`** is the only member of the family that needs no connection and no target at all -- it loads the schema package and statically lints it: malformed load, accidental duplicates, dangling foreign keys, undefined tokens, and JSON-schema violations, all caught from the files on disk. Because it needs nothing but the package itself, it's cheap enough to run on every pull request. It exits `0` clean (or warnings-only), `2` on any error. See [`--Validate` Reference](../reference/validate.md) for every check it runs.

**`--TestConnection`** opens a connection to every configured server (primary plus any secondary servers), runs a liveness query, and validates that each server meets the product's declared `MinimumVersion` floor. Nothing is read, generated, or deployed. It exits `0` when every server connects and clears the floor, `2` on any connection failure or version violation.

**`--PreviewTargets`** does everything `--TestConnection` does, then prints a read-only per-template report of the databases and schemas the deployment would target -- the exact set of work units a full quench would process, without processing any of them. A template marked `RequireAtLeastOneTarget` that resolves nothing fails the preview, so a misconfigured environment is caught here rather than at run time. Same exit codes: `0` on pass, `2` on any connection failure, version violation, or required-template match miss.

Because every switch in the family returns `0` for go and `2` for stop, they drop straight into a pipeline as a layered readiness gate ahead of the deploy step.

**Readiness gate (PowerShell / bash):**

```powershell
# Abort the deploy if any pre-flight check fails
foreach ($gate in '--Validate', '--TestConnection', '--PreviewTargets') {
    schemaquench $gate
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Pre-flight $gate failed - aborting deploy"
        exit 1
    }
}

# Only reached when every gate passes:
schemaquench
```

```bash
# Abort the deploy if any pre-flight check fails
schemaquench --Validate         || { echo "Package validation failed — aborting deploy"; exit 1; }
schemaquench --TestConnection   || { echo "Pre-flight failed — aborting deploy"; exit 1; }
schemaquench --PreviewTargets   || { echo "Target preview failed — aborting deploy"; exit 1; }

# Only reached when every gate passes:
schemaquench
```

> **Why `$LASTEXITCODE` and not `$?`.** `schemaquench` is a native executable, not a PowerShell cmdlet, so PowerShell reports its result through `$LASTEXITCODE` rather than through the terminating-error pipeline. Checking `$LASTEXITCODE` explicitly after each call is what makes the gate actually gate — a bare `schemaquench --Validate` on its own line will not stop the script on exit `2`.

This complements the WhatIf-in-PR pattern below: `--Validate` catches structural problems in the package itself with no database at all, WhatIf validates *the change* against a disposable database during review, and `--TestConnection`/`--PreviewTargets` validate *the live target environment* immediately before a real deployment. For the full behavior of the connection-based switches -- secondary-server handling, the version-floor rules, and the target-report format -- see [SchemaQuench -- Pre-flight diagnostics](../reference/schemaquench.md#pre-flight-diagnostics).

## The WhatIf-in-PR pattern

This is the most powerful CI pattern you can build with SchemaSmith. It catches deployment failures before code reaches your main branch -- not after.

**The idea:** run SchemaQuench in WhatIf mode on every pull request that touches schema files. WhatIf performs the full deployment logic -- validation scripts, token replacement, DDL generation, dependency resolution -- without executing any changes. If WhatIf succeeds, the PR is deployable. If it fails, the author knows exactly what broke before anyone reviews the code.

### PR pipeline: validate the change

The PR pipeline spins up a disposable database container matching the target platform, deploys the base branch schema to establish the current state, then runs WhatIf against the PR branch:

```yaml
# GitHub Actions — WhatIf validation on PRs (SQL Server example)
name: Validate Schema Change

on:
  pull_request:
    paths:
      - 'Schema/**'

jobs:
  whatif:
    runs-on: self-hosted
    services:
      sqlserver:
        image: mcr.microsoft.com/mssql/server:2022-latest
        env:
          ACCEPT_EULA: Y
          SA_PASSWORD: YourStr0ngPassword!
        ports:
          - 1433:1433

    steps:
      - name: Checkout PR branch
        uses: actions/checkout@v5

      - name: Deploy base schema
        env:
          SmithySettings_SchemaPackagePath: ${{ github.workspace }}
          SmithySettings_Target__Server: localhost
          SmithySettings_Target__User: sa
          SmithySettings_Target__Password: YourStr0ngPassword!
        run: |
          git checkout ${{ github.event.pull_request.base.sha }}
          schemaquench

      - name: WhatIf PR changes
        env:
          SmithySettings_SchemaPackagePath: ${{ github.workspace }}
          SmithySettings_Target__Server: localhost
          SmithySettings_Target__User: sa
          SmithySettings_Target__Password: YourStr0ngPassword!
          SmithySettings_WhatIfONLY: "true"
        run: |
          git checkout ${{ github.sha }}
          schemaquench
```

The exact same shape works for PostgreSQL (swap the service image to `postgres:16`), MySQL (`mysql:8.4`), and MariaDB (`mariadb:11.4`): the same `SmithySettings_Target__Server`, `__User` and `__Password` variables carry the connection, with `SmithySettings_Target__Port` when the service is not on the engine's default port. The SchemaQuench invocation is identical -- the platform adapter comes from the package.

If WhatIf fails, the PR check fails. The author sees exactly which SQL statement would have broken, which token was missing, which dependency couldn't be resolved. Fix it in the PR, not in production.

### Merge pipeline: deploy through environments

Once the PR merges, the deployment pipeline takes over. A typical flow:

1. **Deploy to staging** -- full SchemaQuench run against the staging database
2. **Run integration tests** -- your application's test suite validates the schema change
3. **Approval gate** -- manual approval before production (most CI platforms support this natively)
4. **Deploy to production** -- same artifact, same SchemaQuench command, different target via environment variables

The combination catches problems at every stage. WhatIf catches SQL errors, missing tokens, and broken references in the PR. Staging deployment catches environment-specific issues. Integration tests catch application-level regressions. The approval gate gives humans the final word.

## Operational Profiles

SchemaQuench has one config surface — a handful of top-level boolean settings — but your pipeline has more than one job. A full release pipeline, a patch-only datafix pipeline, a PR validation check, and an idempotency gate each call for a different posture. These six settings control which posture you're in, and all six work identically on SQL Server, PostgreSQL, MySQL, and MariaDB.

### Full release pipeline

The standard deployment profile. Structural changes land, helper procedures stay current, and tables removed from the product are caught early.

```json
{
  "KindleTheForge": true,
  "UpdateTables": true,
  "WhatIfONLY": false,
  "DropTablesRemovedFromProduct": true
}
```

`DropTablesRemovedFromProduct` is environment-dependent. Set `true` in CI and staging to catch removals early. In production many teams set it `false` for rollback safety — the next release can always clean it up once the window passes. See [DropTablesRemovedFromProduct](../reference/configuration.md#droptablesremovedfromproduct) and the rollback guidance in [Chapter 08](08-rollback-and-recovery.md) for the full reasoning.

### Datafix patch pipeline

Migration scripts only, between structural releases -- a data patch, a hotfix, a bulk load -- with *SchemaSmith itself* making no structural change. The four-flag profile that puts SchemaQuench in that posture, the per-flag reasoning, and the patterns that pair with it are defined once, in [Partial-Package Deployments (Data Fixes)](../reference/schemaquench.md#partial-package-deployments-data-fixes); the least-privilege grant sets a datafix account needs on each engine are in the [datafix-role grants reference](../reference/datafix-role-grants.md).

### WhatIf PR check

WhatIf runs the full deployment logic — validation, token replacement, DDL generation, dependency resolution — without touching a real database. Wire it up as a PR gate against a disposable database container and catch SQL errors, missing tokens, and broken references before code reaches your main branch.

```json
{
  "WhatIfONLY": true
}
```

The [WhatIf-in-PR pattern](#the-whatif-in-pr-pattern) above shows a complete pipeline for this. Once you trust the package and the pipeline, direct deploys are the normal mode — WhatIf earns its keep during complex migrations and when you're working with an unfamiliar target, not as a standing gate on every production run.

### Drift check

Did someone change production by hand since the last release? `--Drift` runs the deploy's decisions as a preview and
changes nothing; it exits `0` when every target matches the package and `5` when one has drifted, so a scheduled job can
alert on it.

```bash
SchemaQuench --Drift
```

`--DriftFailOn:drop` narrows the gate to removals, and `--DriftFailOn:migrations` fails a target whose release is not
deployed yet. On MySQL and MariaDB, either set `KindleTheForge: false` against targets deployed with this version, or
point `Target:DriftHelperDatabase` at a database of its own so the target is not touched. See
[Drift Checks](../reference/schemaquench.md#drift-checks).

A job that turns kindling off -- a drift check, or a preview or deploy that updates tables -- first checks that the helpers
in each database are the ones its SchemaQuench version installs with the job's settings, and stops that target with exit
code `2`, changing no object, when they are not. So when you upgrade the tools, let one deploy with kindling on, using the
settings those jobs use, reach each database before the jobs that turn it off. See [KindleTheForge](../reference/schemaquench.md#kindletheforge).

### Idempotency CI check

Runs every object script and `[ALWAYS]` script twice in sequence and requires both passes to succeed. A strong guarantee that your scripts are truly stateless and can be re-applied after a partial failure.

```json
{
  "WhatIfONLY": false,
  "RunScriptsTwice": true,
  "DropTablesRemovedFromProduct": true
}
```

Run this against a disposable database in CI — it is not meant for production targets. `RunScriptsTwice` is an idempotency check, not a dependency-resolution mechanism: the retry loop already handles inter-object dependencies. Run-once migration scripts are excluded from the double-run.

## Tracing a run

Every deployment summary names the run that wrote it: a run id, the package's content hash, the commit and branch, and the pipeline run with its link. On GitHub Actions, Azure DevOps, GitLab and Jenkins that needs no setup. Add a label your team recognises, and on any other system the pipeline facts, with the [run identity settings](../reference/configuration.md#run-identity-settings):

```bash
SchemaQuench --RunLabel:2026.11.3
```

Archive `SchemaQuench - Summary.json` with the build, and any summary found later says which release, commit and pipeline run it came from. Two targets whose `run.package.contentHash` match received the same package, even when it was deployed from an artifact with no commit to compare. The fields: [Run identity](../reference/deployment-summary-report.md#run-identity).

## Structured logs

A pipeline's logs usually end up in a log platform, and a platform wants fields, not prose. Set `LogFormat` to `json` and every tool writes one JSON object per line, to the console and to its log files:

```bash
SchemaQuench --LogFormat:json
```

```json
{"timestamp":"2026-11-09T14:03:22.123Z","level":"info","message":"Quenching tables","tool":"SchemaQuench","runId":"5d2c1a0e-7f3b-4a55-9a0c-1c2f6f0e8b11","logger":"progress","server":"sql01","database":"Billing_0042","template":"Tenant"}
```

The fields are the ones collectors pick up without parse rules -- `timestamp`, `level`, `message` -- plus what you would otherwise have to cut out of the text: the `tool`, the `runId`, and on a target's lines the `server`, `database`, `schema` and `template`. So "every error from last night's deploy to tenant 42" is a filter, not a regular expression.

Two things make it safe to switch on in an existing pipeline. The log files keep their names, so a collector already tailing `SchemaQuench - Progress.log` keeps working. And `runId` is the same id the deployment summary carries, so a log line and a `Summary.json` join on it.

The setting works in all four tools and, like any setting, can come from the settings file, the `SmithySettings_LogFormat` environment variable, or the command line. The default is `text`. The field list is in [Structured logs](../reference/configuration.md#structured-logs).

## Deployment record

The deployment summary is a file, and files end up somewhere else. So every deployment also leaves a row in the target itself, in `SchemaSmith.DeploymentHistory` (`SchemaSmith_DeploymentHistory` on MySQL and MariaDB): one row per template deployed to a database, or per schema for a schema template. Months later, with no build artifacts to hand, the database can still say when it was last deployed, from which commit, by whom, and how that ended.

**What a row holds.** The run's id, the product, template and schema; when it started and finished (UTC); the outcome and how many changes the run applied; the SchemaQuench version and the package's content hash; the commit, branch, run label and pipeline link from the [run identity](../reference/deployment-summary-report.md#run-identity); who ran it and the login the database saw. Names only -- never a credential.

**How a row ends.** It is written as `Started` before the first change, so a run that dies a moment later still leaves it. When the target finishes it becomes `Success`, `Failed`, or `Incomplete` (the target lacked a feature the package declares). A row still `Started` is a run that never finished, or one still going.

The last deployments to a database:

```sql
-- SQL Server
SELECT TOP (5) StartedUtc, Outcome, Template, RunLabel, SourceCommit, DeployedAs
  FROM SchemaSmith.DeploymentHistory ORDER BY StartedUtc DESC;
```

```sql
-- PostgreSQL
SELECT "StartedUtc", "Outcome", "Template", "RunLabel", "SourceCommit", "DeployedAs"
  FROM "SchemaSmith"."DeploymentHistory" ORDER BY "StartedUtc" DESC LIMIT 5;
```

```sql
-- MySQL and MariaDB
SELECT StartedUtc, Outcome, Template, RunLabel, SourceCommit, DeployedAs
  FROM SchemaSmith_DeploymentHistory ORDER BY StartedUtc DESC LIMIT 5;
```

The row's `RunId` is the `run.id` of that run's `Summary.json`, and the `runId` on its JSON log lines, so the three find each other.

| Setting | Default | Effect |
|---|---|---|
| `DeploymentHistory` | `on` | `off` writes no rows. |
| `DeploymentHistoryRetentionDays` | `400` | After each deployment, this product's rows that started longer ago than this are removed. `0` keeps everything. |

> **Note:** The record is evidence, never a gate. SchemaQuench does not read the table to decide anything, and a row that cannot be written is one warning in the log -- the deploy goes on. Preview and check runs (`--WhatIf`, `--Drift`) write nothing.

Every column and more queries are in [Deployment Record](../reference/schemaquench.md#deployment-record).

## Secret management

Every CI/CD platform has a built-in secret store. SchemaSmith's environment variable model was designed to work with all of them -- every sensitive setting injected at runtime, nothing stored in files committed to source control.

| Platform | Secret storage | How it works |
|---|---|---|
| GitHub Actions | Repository Secrets | Referenced as `${{ secrets.NAME }}` in workflow env blocks |
| Jenkins | Credentials Plugin | Bound to environment variables via `credentials('id')` |
| GitLab CI | CI/CD Variables (masked) | Referenced as `$NAME` in job variables, masked in logs |
| Azure DevOps | Variable Groups / Key Vault | Referenced as `$(NAME)` in pipeline env blocks |

The pattern is the same regardless of platform: store the credential in the platform's secret store, reference it in the pipeline definition, and SchemaSmith picks it up as an environment variable. No custom integration, no plugins, no secret management SDKs. The tools read environment variables -- your platform manages the secrets.

**Deploy account.** The credential the pipeline injects should be a dedicated login, not a shared admin. A full release needs rights to create and alter the objects the package declares and to install SchemaSmith's own helper objects in the target database -- WhatIf installs them too, so a WhatIf-only account needs the same. What a full quench needs on each engine is in [Permissions](../reference/schemaquench.md#permissions); the much smaller grant set a datafix-only pipeline can run with is in the [datafix-role grants reference](../reference/datafix-role-grants.md).

## Best practices

**Test in dev first.** Deploy to a development environment restored from a production backup before promoting anywhere. This catches edge cases that only appear with real data volumes and real object counts.

**Separate config per environment with env vars.** The same schema package deploys everywhere. Environment variables differentiate targets -- server, credentials, script tokens. No environment-specific config files to maintain, no risk of deploying the wrong config to the wrong server.

**Validate before deploying.** Run `schemaquench --Validate` on every PR to catch structural problems -- malformed files, duplicates, dangling references, undefined tokens, JSON-schema violations -- without a database. One command, one exit code, the same on every CI platform and every engine. See [Testing and Validation](06-testing-and-validation.md#schema-validation-in-ci) for the full pattern.

**WhatIf for tricky changes.** Reach for WhatIf when you're validating a complex migration, deploying an unfamiliar package, or working with an unfamiliar target. It costs minutes in CI and surfaces exactly which SQL statement or token would fail before it hits a real database. Once you trust the package and the pipeline, direct deploys are the normal mode.

**Build once, deploy the same artifact.** Zip your schema package, version it, store it. Deploy that same zip to dev, staging, and production. If you rebuild per environment, you're not testing what you're deploying.

**Keep SchemaQuench on the runner, not in the pipeline.** Pre-install the binary on your self-hosted runners or agents. This keeps pipeline definitions clean and avoids downloading tools on every run.

**One deploy per target.** Give each target one deployment at a time, with a pipeline concurrency group or a lock on the environment. A second deploy of the same product that overlaps the first fails that target at once and changes nothing, but only the pipeline can keep releases in order; see [Two deploys at once](11-edge-cases.md#two-deploys-at-once).

---

Your pipeline's set -- schema changes deploy automatically, validated at every stage. One artifact. Every environment. No manual steps. But what happens when you need to go backwards? The next chapter covers rollback and recovery. [Rollback and Recovery](08-rollback-and-recovery.md)
