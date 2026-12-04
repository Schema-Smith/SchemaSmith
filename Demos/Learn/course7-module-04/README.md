# Course 7, Module 4 — Operating the fleet safely (lab)

Goal: run a schema change across the **whole fleet at once** — and come out the other side with the fleet
whole even when one tenant goes wrong. You'll preview the roster before you touch anything, tune how hard
the run hits your servers, find a drifted tenant with a drift check, watch it fail while the rest sail
through, then **resume** — redeploying only the tenant you fixed, not the ones already done. All four engines.

This is the capstone. Do Modules 1–3 first — you're now *operating* the fleet those modules built.

## Before you start

- The [sandbox](../docker) is up and verified (all four engines healthy).
- The fleet exists — run [`../course7-setup`](../course7-setup) once (creates `fleet_tenant_001`…`005`).
- The CLI is on your PATH — `schemaquench --version` answers **2.8.0** or later. Step 3's drift check needs the
  release after 2.8.0, **2026.12.0**; until it is out, that check runs only on a CLI built from `main`.

Each engine folder ships the same native `Shop` `Package/` as Modules 1–3, plus two settings files and two
drift helpers. The roster is **discovery-driven** — the template's `DatabaseIdentificationScript` finds
every `fleet_tenant_*` database, exactly as in Module 1. No `TemplateTargets` here; this module is about
running the discovered fleet safely.

| File | What it's for |
| --- | --- |
| `quench.settings.json` | The baseline fleet run. |
| `quench.settings.tuned.json` | Same run with `MaxThreads: 3` — the throttle. |
| `drift-tenant-003.sql` | Puts `fleet_tenant_003` into a state that fails to deploy. |
| `reset-tenant-003.sql` | Fixes the drift so the resume can finish it. |

## Step 1: Look before you leap — `--PreviewTargets`

Before a fleet-wide run, confirm the fleet you *think* you're about to hit. `--PreviewTargets` resolves the
whole roster and prints it — and deploys **nothing**:

```bash
# from course7-module-04/<engine>
schemaquench --ConfigFile:quench.settings.json --PreviewTargets
```

```
Pre-flight diagnostics for Shop (--PreviewTargets)
Template: Main [required]
  db: fleet_tenant_001
  db: fleet_tenant_002
  db: fleet_tenant_003
  db: fleet_tenant_004
  db: fleet_tenant_005
RESULT: PASS
```

Exit code `0`, not a single object touched. This is your dry-run over the *targets* — the roster the run
would fan out across. (If a required template resolved to zero databases, you'd get `RESULT: FAIL` and exit
`2` instead — a fleet run that would have quietly done nothing, caught before it started.)

## Step 2: Tune the throttle — `MaxThreads`

SchemaSmith deploys the fleet through one bounded pool of worker threads — **not** one thread per server.
`MaxThreads` sets the ceiling: default **10**, valid range **1–20**. A value outside it warns (`MaxThreads '0' is not a whole number from 1 to 20; using 10.`) and runs with 10. Lower it to be gentle on a shared
admin box; raise it for headroom on a large fleet. `quench.settings.tuned.json` pins it to `3`:

```json
{
  "MaxThreads": 3,
  ...
}
```

```bash
# from course7-module-04/<engine>
schemaquench --ConfigFile:quench.settings.tuned.json
```

```
  MaxThreads: 3
...
Completed quench of Shop
```

All five tenants deploy, at most three at a time. One knob, one number — the difference between a polite
rollout and one that saturates your I/O.

## Step 3: The big run — one tenant drifts

Real fleets drift. One tenant's schema gets touched out-of-band and no longer matches the package. Simulate
it — `drift-tenant-003.sql` relaxes `fleet_tenant_003`'s `Product.Sku` to allow NULLs and parks a row with a
NULL `Sku` in it. Each engine has its own copy; run the line for your engine:

```bash
# from course7-module-04
../lab-sql.sh sqlserver fleet_tenant_003 --file sqlserver/drift-tenant-003.sql
../lab-sql.sh postgres fleet_tenant_003 --file postgres/drift-tenant-003.sql
../lab-sql.sh mysql fleet_tenant_003 --file mysql/drift-tenant-003.sql
../lab-sql.sh mariadb fleet_tenant_003 --file mariadb/drift-tenant-003.sql
```

You know which tenant drifted because you did it. On a real fleet you find out from a check. `--Drift` runs
the deploy's own decisions against every tenant as a preview, changes nothing, and answers with an exit code:

```bash
# from course7-module-04/<engine>
SmithySettings_KindleTheForge=false   schemaquench --ConfigFile:quench.settings.json --Drift
```

```
  Main: no drift on 4 of 5 target(s), e.g. localhost,11433.fleet_tenant_001
  Main: drift, plan 4d15f96aeed4 on 1 of 5 target(s), e.g. localhost,11433.fleet_tenant_003
Drift found on 1 of 5 target(s)
```

Exit `5`. The fan-out prints one line per distinct plan, not one per tenant: tenants that need the same changes
share a plan, so fifty tenants all missing the same index would read `on 50 of 50`, and the odd one out gets a
line of its own. (The plan id differs by engine.) Above those lines, the log shows the statement a deploy would
run on `fleet_tenant_003`:

```
[localhost,11433].[fleet_tenant_003]       ALTER TABLE [dbo].[Product] ALTER COLUMN [Sku] VARCHAR(64) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL;
```

`KindleTheForge=false` makes the check use the helpers Step 2's deploy installed, so it writes nothing to the
fleet (Course 3 Module 6 covers the other ways to run it). What the check can't tell you is that this statement
will fail: the NULL is a row, and a drift check reads the plan, not the data.

Now run the fleet. Wire a checkpoint directory in — you'll need it in Step 4:

```bash
# from course7-module-04/<engine>
schemaquench --ConfigFile:quench.settings.json --CheckpointDirectory:./checkpoints
```

`fleet_tenant_003` can't reconcile `Sku` back to NOT NULL — it holds a NULL — so that one work unit fails.
Because `ContinueOnDatabaseFailure` defaults to **true**, the rest of the fleet finishes anyway:

```
[localhost,11433].[fleet_tenant_003] FAILED to quench:
Msg 515, Line 2: Cannot insert the value NULL into column 'Sku', table 'fleet_tenant_003.dbo.Product'; column does not allow nulls. UPDATE fails.
[localhost,11433].[fleet_tenant_001] Successfully Quenched
[localhost,11433].[fleet_tenant_002] Successfully Quenched
[localhost,11433].[fleet_tenant_004] Successfully Quenched
[localhost,11433].[fleet_tenant_005] Successfully Quenched
ERROR: Template 'Main' had 1 failed work unit(s)
ERROR: One or more database quenches FAILED
```

Four of five succeeded; one failed; the run exits `2` (partial failure). The exact reconcile error is
engine-specific — PostgreSQL says `column "sku" of relation "product" contains null values`, MySQL says
`Invalid use of NULL value`, MariaDB `Data truncated for column 'Sku' at row 1` — but the fleet-level behavior is identical on
all four: one fails, the rest finish, exit `2`, and `Template 'Main' had 1 failed work unit(s)` names the
count.

> **The opposite posture.** Set `"ContinueOnDatabaseFailure": false` on the `Main` template (in
> `Package/Templates/Main/Template.json`) and the run **aborts at the first failure** instead — tenants
> after the failing one are never attempted. With a bounded pool the contrast is stark: where continue mode
> finished four tenants, abort mode finishes only the ones that ran before the failure. Both modes print
> `One or more database quenches FAILED` and exit `2` — that line is the run-level verdict, not the
> difference. The difference is what *didn't* run. Continue is the fleet default because one bad tenant
> shouldn't hold the other 999 hostage.

## Step 4: Resume — redeploy only the tail

You've triaged: the failure was one drifted tenant. Fix it — `reset-tenant-003.sql` clears the offending
row so `Sku` can go back to NOT NULL:

```bash
# from course7-module-04
../lab-sql.sh sqlserver fleet_tenant_003 --file sqlserver/reset-tenant-003.sql
../lab-sql.sh postgres fleet_tenant_003 --file postgres/reset-tenant-003.sql
../lab-sql.sh mysql fleet_tenant_003 --file mysql/reset-tenant-003.sql
../lab-sql.sh mariadb fleet_tenant_003 --file mariadb/reset-tenant-003.sql
```

Now **resume** the run. The failed run left its checkpoints behind (a clean run deletes them); `--ResumeQuench`
picks up where it stopped:

```bash
# from course7-module-04/<engine>
schemaquench --ConfigFile:quench.settings.json --CheckpointDirectory:./checkpoints --ResumeQuench
```

```
[localhost,11433].[fleet_tenant_005]   [fleet_tenant_005] Resuming from checkpoint (Completed Steps: 5, Completed Scripts: 0)
[localhost,11433].[fleet_tenant_004]   [fleet_tenant_004] Resuming from checkpoint (Completed Steps: 5, Completed Scripts: 0)
[localhost,11433].[fleet_tenant_001]   [fleet_tenant_001] Resuming from checkpoint (Completed Steps: 5, Completed Scripts: 0)
[localhost,11433].[fleet_tenant_002]   [fleet_tenant_002] Resuming from checkpoint (Completed Steps: 5, Completed Scripts: 0)
...
[localhost,11433].[fleet_tenant_003] Successfully Quenched
```

Read the checkpoint counts: the four that finished are at `Completed Steps: 5` — every checkpointed step
already done, so they skip past all of them. `fleet_tenant_003` has no resume line: it failed inside its
first checkpointed step, so it had no checkpoint to resume from, and it starts over from the top and
finishes. The run exits `0`, and on that clean success the checkpoint files are deleted.
On a thousand-tenant fleet where 999 succeeded, resume means you redeploy **one** — not all thousand.
The run's summary says so too: `SchemaQuench - Summary.json` carries `"resumedFromCheckpoint": true` in `run`.

> **Sidebar — two runs, one checkpoint folder.** A checkpoint file is named by product, template, server name
> and database. Two runs that reach the same names — two pipelines on one agent, or this lab's MySQL and MariaDB
> runs, which are both `localhost` — would read each other's progress if they both resumed from one folder, and
> skip work the other had done. Only `--ResumeQuench` reads a checkpoint, so plain runs side by side are safe;
> give each run you might resume its own `--CheckpointDirectory`, as this step does.

## Step 5: Do it on PostgreSQL, MySQL, and MariaDB

Same moves in `postgres/`, `mysql/`, and `mariadb/`. `--PreviewTargets`, `MaxThreads`, `--Drift`,
`ContinueOnDatabaseFailure`, and `--ResumeQuench` behave identically on all four engines — only the
drifted-tenant reconcile message differs (shown above). Use each engine's `drift-tenant-003.sql` /
`reset-tenant-003.sql` (they run against the `fleet_tenant_003` database directly — see the header
comment in each file).

## Cleanup

Each engine's `reset-tenant-003.sql` already returns `fleet_tenant_003` to a clean, deployable state. If you
ran the abort-mode aside, revert the `Template.json` edit too. Delete any leftover `./checkpoints` directory
(the successful resume removes the checkpoint files; the empty folder is harmless):

```bash
# from course7-module-04
rm -rf sqlserver/checkpoints postgres/checkpoints mysql/checkpoints mariadb/checkpoints
```

## The principle

A fleet-wide deploy shouldn't be a leap of faith. Preview tells you the blast radius before you commit, and
a drift check tells you which tenants no longer match.
`MaxThreads` controls how hard it lands. `ContinueOnDatabaseFailure` keeps one sick tenant from stopping the
rest. And `--ResumeQuench` turns a partial failure into a one-tenant fix-up instead of a full redo. That's
what it takes to run SchemaSmith as fleet infrastructure — not just to deploy the fleet, but to operate it
on the day something goes wrong.

Next up — Module 5, the diagnostic capstone: when a fleet-wide run comes back with more than one tenant
failed, in different phases, you'll locate each tenant's evidence, name the phase, and resume with intent.
