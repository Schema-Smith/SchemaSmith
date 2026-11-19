# Course 3, Module 7 — Governance: who approved this change (lab)

Goal: put a schema package behind the controls a team already trusts for code, and then answer the question an
auditor asks six months later: **who approved the change that's in production, and what did they see?**

SchemaSmith doesn't hold approvals. Your source control and your CI do. This lab wires the three pieces together on a
GitHub repository you own:

1. **Review.** A pull request runs `--Validate` and a WhatIf against production, and the plan is posted on the pull
   request. The reviewer approves the plan, not a guess about it.
2. **Promotion.** The merge deploys `staging`, then checks staging with `--Drift`. Exit `0` is the gate. The
   `production` job waits for a named reviewer.
3. **Audit.** Production's deployment-history row names the commit and the pipeline run. The commit leads
   to the pull request, the run leads to the approval.

All four engines. Each engine folder holds the `Shop` package and the workflow, and nothing else differs between them
except connection settings.

## Layout

```
course3-module-07/
  <engine>/Package/                     the Shop package (Customer, Product, SalesOrder, OrderItem)
  <engine>/.github/workflows/schema.yml the pipeline: review, staging, production
```

`<engine>` is `sqlserver`, `postgres`, `mysql`, or `mariadb`.

## Before you start

- The [sandbox](../docker) is up and all four engines are healthy. The deploy creates `orders_staging` and
  `orders_production` itself (`TemplateTargets` with `CreateIfMissing`), so there's no setup script.
- A GitHub account, and the [GitHub CLI](https://cli.github.com/) signed in (`gh auth status`). Every GitHub step
  below also works in the web UI; the `gh` lines are there so you can see exactly what gets set.
- `git`, and `jq` on the machine that will run the jobs. The action uses `jq` to post the pull-request comment and
  raise annotations; without it the run still deploys and says so in a notice. On Windows the jobs run in Git Bash,
  so install Git for Windows.
- **The SchemaSmith Deploy action at 2026.12.0.** The workflow pins `Schema-Smith/schemasmith-deploy@v2026.12.0`,
  the first release with `mode: drift` and the pull-request comment. Until that release is published, the tag doesn't
  exist and the workflow can't start.

### A public repository, and why

The production gate is a GitHub **environment** with a **required reviewer**. GitHub offers required reviewers on
public repositories on every plan. On a private repository it needs a plan that includes them: a free personal
account and a GitHub Team organization are both refused. So this lab uses a public repository. If your organization's
plan allows required reviewers on private repositories, use a private one; nothing else changes.

### What the self-hosted runner is

The jobs have to reach the sandbox on `localhost`, and a GitHub-hosted runner can't. A **self-hosted runner** is a
small agent you start on your own machine. It asks GitHub for jobs from **your repository only** and runs them here.
You'll run it in a terminal for the length of the lab and remove it at the end.

On a public repository anyone can open a pull request, and a pull request runs the workflow. Two settings keep that
off your machine. The first is GitHub's, set in step 1: workflows from outside contributors wait until you approve
them. The second is the runner's lifetime: when the lab is over, remove it (cleanup, at the end).

## Step 1 — Create the repository and its two environments

```bash
gh repo create <you>/schema-governance-lab --public --clone
cd schema-governance-lab
R=<you>/schema-governance-lab

# Outside contributors' workflows wait for your approval.
gh api -X PUT repos/$R/actions/permissions/fork-pr-contributor-approval -f approval_policy=all_external_contributors

# staging: no rules. production: you are the required reviewer.
gh api -X PUT repos/$R/environments/staging
ME=$(gh api user --jq .id)
gh api -X PUT repos/$R/environments/production --input - <<EOF
{ "reviewers": [ { "type": "User", "id": $ME } ], "prevent_self_review": false }
EOF
```

`prevent_self_review: false` lets you approve your own deploy, because in this lab you're the whole team. On a real
team, turn it on and name the people or team who sign off on production.

## Step 2 — Tell the workflow where the database is

Server, user and port are repository **variables**; the password is a **secret**, so it never appears in a log.

| Engine | `DB_SERVER` | `DB_PORT` | `DB_USER` |
| --- | --- | --- | --- |
| SQL Server | `localhost,11433` | (not used) | `sa` |
| PostgreSQL | `localhost` | `15432` | `postgres` |
| MySQL | `localhost` | `13306` | `root` |
| MariaDB | `localhost` | `13307` | `root` |

```bash
gh variable set DB_SERVER -b 'localhost'      # your engine's row
gh variable set DB_PORT -b '15432'            # skip on SQL Server
gh variable set DB_USER -b 'postgres'
gh secret set DB_PASSWORD -b 'Learn!Passw0rd'
```

## Step 3 — Start a runner

In the repository on GitHub: **Settings → Actions → Runners → New self-hosted runner**. Pick your OS, and follow the
download and `config` lines on that page in a new folder outside the repository. Then start it in the foreground:

```bash
./run.sh        # macOS, Linux
run.cmd         # Windows: start it from a Git Bash window, so the jobs find Git's bash first
```

```
√ Connected to GitHub
Listening for Jobs
```

Leave that terminal open.

## Step 4 — Push the package: the first deploy

Copy your engine's folder into the repository root, `.github` included, and push:

```bash
# from the repository root
cp -r <path-to>/Demos/Learn/course3-module-07/postgres/. .
git add .
git commit -m "Shop package and schema pipeline"
git push
```

The push starts the `schema` workflow. `staging` deploys and runs its drift gate. Then `production` stops:

```bash
gh run list --limit 1
gh run view <run-id>
```

```
JOBS
✓ staging in 48s
- review in 0s
* production
```

`review` only runs for pull requests, so it's skipped here. `production` is waiting for you. On the run's page,
**Review deployments → production → Approve and deploy**. Or from the terminal:

```bash
ENV_ID=$(gh api repos/$R/actions/runs/<run-id>/pending_deployments --jq '.[0].environment.id')
gh api -X POST repos/$R/actions/runs/<run-id>/pending_deployments \
  -F "environment_ids[]=$ENV_ID" -f state=approved -f comment="First deploy"
```

Production deploys, then checks itself. Both databases now hold the `Shop` schema. In each deploy job's log, the
drift step ends:

```
  Main: no drift on all 1 target(s)
No drift on 1 target(s)
```

## Step 5 — Change the schema in a pull request

Add a nullable `Phone` column to `Customer`. Append this to the `Columns` array in
`Package/Templates/Main/Tables/<Customer's file>`:

| Engine | Column |
| --- | --- |
| SQL Server | `{ "Name": "[Phone]", "DataType": "VARCHAR(30)", "Nullable": true }` |
| PostgreSQL | `{ "Name": "phone", "DataType": "VARCHAR(30)", "Nullable": true }` |
| MySQL, MariaDB | `` { "Name": "`Phone`", "DataType": "VARCHAR(30)", "Nullable": true } `` |

Match how the file names its other columns (`[CustomerId]`, `customer_id`, `` `CustomerId` ``).

```bash
git checkout -b add-customer-phone
git commit -am "Customer: add Phone"
git push -u origin add-customer-phone
gh pr create --title "Customer: add Phone" --body "Adds a nullable Phone column to Customer."
```

The `review` job validates the package and runs a WhatIf against **production**, because production is what this
change will eventually hit. A minute later the plan is on the pull request, posted by `github-actions[bot]`:

```
# Deployment Summary

- Product: Shop
- Platform: SqlServer
- Mode: WhatIf
- Outcome: Success
...
## Targets (1)
- localhost,11433 / orders_production — Main — Success — 3653ms
...
## Object Changes
- Created: tables=0, columns=1, indexes=0, constraints=0, foreignKeys=0, procedures=0, views=0, functions=0
...
## Changes (1)
### localhost,11433 / orders_production
- column `[dbo].[Customer].[Phone]` would be created
```

One column created, nothing dropped, on the database the reviewer cares about, and the comment names it: the reviewer
reads `column [dbo].[Customer].[Phone] would be created` on the pull request itself, without opening the job. Push
another commit to the branch and the same comment is updated, not duplicated. The statement that would add it is in
the `review` job's log, under the WhatIf step, for anyone who wants the SQL:

```
RAISERROR('  Adding 1 new columns to [dbo].[Customer]', 10, 100) WITH NOWAIT;
```

## Step 6 — Merge, promote, approve

```bash
gh pr merge --merge --delete-branch
```

The merge is a push to `main`, so the same three-stage run starts again. `staging` gets the column and must pass
`--Drift` before `production` is even offered. Approve production as in step 4, this time with a comment that says what
you reviewed:

```bash
gh api -X POST repos/$R/actions/runs/<run-id>/pending_deployments \
  -F "environment_ids[]=$ENV_ID" -f state=approved -f comment="Reviewed PR #1: adds Customer.Phone"
```

If the staging gate exits `5`, something on staging doesn't match the package after the deploy, and production
never starts. That's the point of putting the check between the two.

## Step 7 — Six months later: who approved this?

Start from the database. Every deploy writes a row to its deployment history. Run your engine's line:

```bash
# from Demos/Learn
../lab-sql.sh sqlserver orders_production \
  "SELECT TOP 1 Id, Outcome, ChangesApplied, SourceCommit, PipelineUrl, Actor, DeployedAs FROM SchemaSmith.DeploymentHistory ORDER BY Id DESC"
../lab-sql.sh postgres orders_production \
  'SELECT "Id", "Outcome", "ChangesApplied", "SourceCommit", "PipelineUrl", "Actor", "DeployedAs" FROM "SchemaSmith"."DeploymentHistory" ORDER BY "Id" DESC LIMIT 1'
../lab-sql.sh mysql orders_production \
  "SELECT Id, Outcome, ChangesApplied, SourceCommit, PipelineUrl, Actor, DeployedAs FROM SchemaSmith_DeploymentHistory ORDER BY Id DESC LIMIT 1"
../lab-sql.sh mariadb orders_production \
  "SELECT Id, Outcome, ChangesApplied, SourceCommit, PipelineUrl, Actor, DeployedAs FROM SchemaSmith_DeploymentHistory ORDER BY Id DESC LIMIT 1"
```

On MySQL and MariaDB a schema is a database, so the table sits in the target database as
`SchemaSmith_DeploymentHistory`. The PostgreSQL row reads:

```
2|Success|1|c70892f5ac11…|https://github.com/<you>/schema-governance-lab/actions/runs/43738299076|<you>|postgres
```

Read it left to right. The second deploy, one change applied. `SourceCommit` is the merge commit. `PipelineUrl` is the
run. `Actor` is the GitHub user whose push started the run; `DeployedAs` is the database login it ran as. Now follow
the two links:

```bash
gh api repos/$R/commits/<SourceCommit>/pulls --jq '.[] | "#\(.number) \(.title), merged \(.merged_at)"'
gh api repos/$R/actions/runs/<run-id>/approvals --jq '.[] | "\(.state) by \(.user.login): \(.comment)"'
```

```
#1 Customer: add Phone, merged 2026-11-15T16:47:57Z
approved by <you>: Reviewed PR #1: adds Customer.Phone
```

The pull request holds the change and the plan that was reviewed. The run holds who approved production, when, and
the job summary of the deploy itself. None of it lives in SchemaSmith, and none of it had to.

## Cleanup

```bash
# 1. In the runner's terminal: Ctrl+C. Then, in the runner's folder, with a removal token from
#    Settings → Actions → Runners → (your runner) → Remove:
./config.sh remove --token <token>        # Windows: config.cmd remove --token <token>

# 2. The two databases (from Demos/Learn)
../lab-sql.sh sqlserver master "DROP DATABASE orders_staging; DROP DATABASE orders_production;"
../lab-sql.sh postgres postgres "DROP DATABASE orders_staging WITH (FORCE)"
../lab-sql.sh postgres postgres "DROP DATABASE orders_production WITH (FORCE)"
../lab-sql.sh mysql mysql "DROP DATABASE orders_staging; DROP DATABASE orders_production;"
../lab-sql.sh mariadb mysql "DROP DATABASE orders_staging; DROP DATABASE orders_production;"

# 3. The repository, if you don't want to keep it
gh repo delete <you>/schema-governance-lab
```

## The principle

A schema tool that asks for its own approvals builds a second, weaker copy of controls your team already runs. Put the
plan where code review happens, put the gate where deployments are already gated, and let the database record point
back at both. Review, promote, audit, with the evidence one link apart at every step.
