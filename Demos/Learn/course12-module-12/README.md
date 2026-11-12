# Course 12, Module 12 — Partitions you declare (lab)

Goal: declare a PostgreSQL partitioned table the way you declare everything else in Course 12, as a file the deploy
compares, and see the posture SchemaSmith takes with it: **create and append, verify, never move rows.** You'll create
a table partitioned by quarter, watch rows land in the right partition, append next quarter with one deploy, and meet
each refusal by name. A partition a scheduler adds by hand is left alone.

One engine: `postgres/`, against `declared_m12`.

## Before you start

- The [sandbox](../docker) is up and the Course 12 databases exist (run [`../course12-setup`](../course12-setup)
  once; it creates `declared_m12`).
- The CLI is on your PATH. Declared partitioning needs **2026.12.0** (`schemaquench --version`); until it's out, run
  this lab on a CLI built from `main`.

## Step 1: Declare a partitioned table

[`postgres/Package/Templates/Main/Tables/public.events.json`](postgres/Package/Templates/Main/Tables/public.events.json)
is an ordinary table with one more property, `Partitioning`: the method, the key, and the partitions, each with its
bound written as PostgreSQL's `\d+` shows it:

```json
"Partitioning": {
  "Method": "RANGE",
  "Expression": "created_at",
  "Partitions": [
    { "Name": "events_2026_q1", "Bound": "FOR VALUES FROM ('2026-01-01') TO ('2026-04-01')" },
    { "Name": "events_2026_q2", "Bound": "FOR VALUES FROM ('2026-04-01') TO ('2026-07-01')" },
    { "Name": "events_default", "Bound": "DEFAULT" }
  ]
}
```

The primary key is `created_at, id`. PostgreSQL requires every key on a partitioned table to include the partition
key, and `--Validate` reports one that doesn't (`SS-PART-005`) before the deploy ever tries. Deploy:

```bash
# from course12-module-12/postgres
schemaquench --ConfigFile:deploy.settings.json      # exit 0
```

```
        Create partition public.events_2026_q1 of events
        Create partition public.events_2026_q2 of events
        Create partition public.events_default of events
```

The partitions are created before any key or index, so `pk_events` reaches all three through the engine. Look at
them as PostgreSQL stores them:

```bash
# from course12-module-12
../lab-sql.sh postgres declared_m12 "SELECT c.relname || ' ' || pg_get_expr(c.relpartbound, c.oid) FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid WHERE i.inhparent = 'public.events'::regclass ORDER BY 1"
# → events_2026_q1 FOR VALUES FROM ('2026-01-01 00:00:00+00') TO ('2026-04-01 00:00:00+00')
# → events_2026_q2 FOR VALUES FROM ('2026-04-01 00:00:00+00') TO ('2026-07-01 00:00:00+00')
# → events_default DEFAULT
```

You wrote `'2026-01-01'` and PostgreSQL stores `'2026-01-01 00:00:00+00'`. A `timestamp with time zone` bound written
without an offset means **UTC**: SchemaSmith creates and compares partitions under UTC whatever your connection's time
zone is, and the two spellings compare as the same bound. A session in New York sees the same partition boundary in
its own clock:

```bash
# from course12-module-12
../lab-sql.sh postgres declared_m12 "SET TIME ZONE 'America/New_York'; SELECT pg_get_expr(c.relpartbound, c.oid) FROM pg_class c WHERE c.relname = 'events_2026_q2'"
# → SET
# → FOR VALUES FROM ('2026-03-31 20:00:00-04') TO ('2026-06-30 20:00:00-04')
```

## Step 2: Rows find their partition

```bash
# from course12-module-12
../lab-sql.sh postgres declared_m12 "INSERT INTO events VALUES (1, '2026-02-10 09:00+00', 'login'), (2, '2026-05-03 18:30+00', 'login'), (3, '2026-08-01 12:00+00', 'logout')"
../lab-sql.sh postgres declared_m12 "SELECT string_agg(tableoid::regclass || ':' || id, ' ' ORDER BY id) FROM events"
# → events_2026_q1:1 events_2026_q2:2 events_default:3
```

February went to Q1, May to Q2. August has no quarter yet, so it went to `events_default`. That last row matters in
the next step. Deploy again, and nothing changes:

```bash
# from course12-module-12/postgres
schemaquench --ConfigFile:deploy.settings.json      # exit 0
```

## Step 3: Append next quarter

Q3 is coming. Add its partition to the declaration:

<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/Templates/Main/Tables/public.events.json append Partitioning.Partitions $'{"Name": "events_2026_q3", "Bound": "FOR VALUES FROM (\'2026-07-01\') TO (\'2026-10-01\')"}' -->
```json
{ "Name": "events_2026_q3", "Bound": "FOR VALUES FROM ('2026-07-01') TO ('2026-10-01')" }
```

```bash
# from course12-module-12/postgres
schemaquench --ConfigFile:deploy.settings.json      # exit 2
```

```
Partition public.events_2026_q3 cannot be added to public.events: its DEFAULT partition events_default holds rows inside the bound FOR VALUES FROM ('2026-07-01') TO ('2026-10-01'). Adding it would move those rows, which SchemaSmith does not do -- move them manually, then redeploy.
```

The August row from Step 2. PostgreSQL *would* move it: attaching a partition moves the matching rows out of
`DEFAULT`, holding a lock on the table while it scans. That's a data migration, and a deploy that started one without
being asked would be a deploy you couldn't predict. So SchemaSmith refuses, names the partition and the bound, and
changes nothing. Here the row is a test row, so delete it:

```bash
# from course12-module-12
../lab-sql.sh postgres declared_m12 "DELETE FROM events WHERE id = 3"
```

One more thing before the deploy. Adding a partition takes an `ACCESS EXCLUSIVE` lock on the whole table, if only
briefly. In an environment that runs `OnlineApply: Require` (Course 6, Module 7), that's refused by name too:

```bash
# from course12-module-12/postgres
SmithySettings_OnlineApply=Require schemaquench --ConfigFile:deploy.settings.json      # exit 2
```

```
OnlineApply is Require, and these cannot be built online: public.events_2026_q3 (adding a partition locks the partitioned table). Set the table's OnlineApply to Prefer to build them with the plain statement.
```

Without it, the append goes through:

```bash
# from course12-module-12/postgres
schemaquench --ConfigFile:deploy.settings.json      # exit 0
```

```
        Create partition public.events_2026_q3 of events
```

That's the routine release for a partitioned table: one line in the file, one deploy.

## Step 4: A changed bound is refused

Somebody decides Q1 should have started on December 1st:

<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/Templates/Main/Tables/public.events.json set "Partitioning.Partitions[Name=events_2026_q1].Bound" $'"FOR VALUES FROM (\'2025-12-01\') TO (\'2026-04-01\')"' -->
```json
{ "Name": "events_2026_q1", "Bound": "FOR VALUES FROM ('2025-12-01') TO ('2026-04-01')" }
```

```bash
# from course12-module-12/postgres
schemaquench --ConfigFile:deploy.settings.json      # exit 2
```

```
Partition public.events_2026_q1 of public.events declares FOR VALUES FROM ('2025-12-01') TO ('2026-04-01'), but is deployed with FOR VALUES FROM ('2026-01-01 00:00:00+00') TO ('2026-04-01 00:00:00+00'). SchemaSmith does not change a partition's bound (that is a DETACH and re-ATTACH, which moves or re-checks rows) -- change it manually, or correct the declared bound to match.
```

The refusal comes before any change, and it says what the change really is. A changed key or a leaf partition's
tablespace is refused the same way. Put the bound back:

<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/Templates/Main/Tables/public.events.json set "Partitioning.Partitions[Name=events_2026_q1].Bound" $'"FOR VALUES FROM (\'2026-01-01\') TO (\'2026-04-01\')"' -->
```json
{ "Name": "events_2026_q1", "Bound": "FOR VALUES FROM ('2026-01-01') TO ('2026-04-01')" }
```

## Step 5: A partition the package doesn't name

Lots of teams let a scheduler (`pg_partman`, a cron job) create partitions ahead of time. Play the scheduler and add
Q4 by hand:

```bash
# from course12-module-12
../lab-sql.sh postgres declared_m12 "CREATE TABLE public.events_2026_q4 PARTITION OF public.events FOR VALUES FROM ('2026-10-01 00:00+00') TO ('2027-01-01 00:00+00')"
```

```bash
# from course12-module-12/postgres
schemaquench --ConfigFile:deploy.settings.json      # exit 0
```

```
        Partition public.events_2026_q4 of public.events is not declared in the package (left as it is; SchemaSmith does not drop or detach partitions)
```

A partition is data. SchemaSmith reports the one it didn't declare and leaves it where it is. So a package and a
partition manager can share a table: the package declares the partitions it cares about, and the manager adds the
rest. If a manager owns every partition, `"Partitions": []` is legal (`--Validate` warns, `SS-PART-023`, in case
that's a mistake).

```bash
# from course12-module-12
../lab-sql.sh postgres declared_m12 "SELECT string_agg(c.relname, ' ' ORDER BY c.relname) FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid WHERE i.inhparent = 'public.events'::regclass"
# → events_2026_q1 events_2026_q2 events_2026_q3 events_2026_q4 events_default
```

## Clean up

```bash
# from course12-module-12
../lab-sql.sh postgres declared_m12 "DROP TABLE IF EXISTS public.events CASCADE"
```

Put the package file back with `git checkout -- .` from this folder if you want to run the module again.

## The principle

A partitioned table is declared like any table, but its partitions hold the rows, so SchemaSmith's posture changes
with them. It creates partitions and appends them. It verifies the ones that exist. It refuses, by name and before
any change, anything that would move or re-check rows. And it never drops a partition it didn't declare. Adding next
quarter is a one-line change; everything else is a decision a person makes.
