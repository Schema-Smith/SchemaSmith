// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using Npgsql;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

// A table rebuild drops every foreign key that references the table, because an inbound key follows the table renamed
// aside. Only keys this package declares came back, so a key another product holds, or one a DBA added, was gone for
// good, and a declared key that was NOT VALID came back validated -- or failed on the orphan rows it had been created
// over. A rebuild now sets every inbound key aside and the foreign-key pass restores it as it was.
[Category("PostgreSQL")]
[Parallelizable(scope: ParallelScope.Self)]
public class RebuildTablePreservationTests : BaseTableQuenchTests
{
    private sealed class Run : IDisposable
    {
        public readonly IDbConnection Conn;
        public readonly string Schema = $"rbk_{Guid.NewGuid().ToString("N")[..8]}";
        public string Other => Schema + "_x";

        public Run(string connectionString, string db)
        {
            Conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(connectionString);
            Conn.Open();
            Conn.ChangeDatabase(db);
            Exec($@"CREATE SCHEMA ""{Schema}""; CREATE SCHEMA ""{Other}"";");
        }

        public void Exec(string sql)
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandTimeout = 300;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public string Scalar(string sql)
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandTimeout = 300;
            cmd.CommandText = sql;
            var v = cmd.ExecuteScalar();
            return v == null || v == DBNull.Value ? null : v.ToString();
        }

        public string Json(string valType, string idType = "INT", bool child = false, string childKey = "fk_child") => $$"""
[ { "Schema": "{{Schema}}", "Name": "Parent", "RebuildPolicy": { "Mode": "ALWAYS" },
    "Columns": [ { "Name": "Id", "DataType": "{{idType}}", "Nullable": false }, { "Name": "Val", "DataType": "{{valType}}", "Nullable": true } ],
    "Indexes": [ { "Name": "pk_parent", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ] }
""" + (child ? $$"""
, { "Schema": "{{Schema}}", "Name": "Child",
    "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "ParentId", "DataType": "INT", "Nullable": true } ],
    "ForeignKeys": [ { "Name": "{{childKey}}", "Columns": "ParentId", "RelatedTableSchema": "{{Schema}}", "RelatedTable": "Parent", "RelatedColumns": "Id" } ] }
""" : "") + "]";

        // On the parent now, validated?
        public string Key(string name) => Scalar(
            $"SELECT CASE WHEN con.confrelid = '\"{Schema}\".\"Parent\"'::regclass THEN '1' ELSE '0' END || '|' || CASE WHEN con.convalidated THEN '1' ELSE '0' END " +
            $"FROM pg_constraint con WHERE con.contype = 'f' AND con.conname = '{name}'");

        public void Dispose()
        {
            Exec($@"DROP SCHEMA IF EXISTS ""{Other}"" CASCADE; DROP SCHEMA IF EXISTS ""{Schema}"" CASCADE;
                    DELETE FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" IN ('{Schema}', '{Other}');");
            Conn.Dispose();
        }
    }

    private void Deploy(Run r, string json, bool dropUnknownIndexes = false) => RunTableQuenchProc(r.Conn.CreateCommand(), json, dropUnknownIndexes: dropUnknownIndexes);

    private string Oid(Run r) => r.Scalar($"SELECT to_regclass('\"{r.Schema}\".\"Parent\"')::oid::text");

    // Paul, 2026-11-10: a rebuild never loses an index the deploy keeps. One the package does not declare is refused by
    // name with DropUnknownIndexes off, before anything changes; with it on the deploy drops it anyway, and the rebuild runs.
    [Test]
    public void AnIndexThePackageDoesNotDeclare_RefusesTheRebuildByName_UnlessDropUnknownIndexes()
    {
        using var r = Seeded();
        r.Exec($@"CREATE INDEX ix_dba ON ""{r.Schema}"".""Parent"" (""Id"", ""Val"")");
        var before = Oid(r);

        var ex = Assert.Catch(() => Deploy(r, r.Json("VARCHAR(60)")));
        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain("ix_dba").And.Contain("Table rebuild refused"));
            Assert.That(Oid(r), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM pg_indexes WHERE schemaname = '{r.Schema}' AND indexname = 'ix_dba'"), Is.EqualTo("1"), "and the index is still there");
        });

        Deploy(r, r.Json("VARCHAR(60)"), dropUnknownIndexes: true);
        Assert.That(Oid(r), Is.Not.EqualTo(before), "with DropUnknownIndexes the rebuild runs");
    }

    private Run Seeded()
    {
        var r = new Run(_connectionString, _mainDb);
        Deploy(r, r.Json("VARCHAR(50)"));
        r.Exec($@"INSERT INTO ""{r.Schema}"".""Parent"" (""Id"", ""Val"") VALUES (1, 'a'), (2, 'b');");
        return r;
    }

    [Test]
    public void AKeyTheProductDoesNotDeclare_SurvivesARebuildOfTheTableItReferences()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL
                    CONSTRAINT fk_other REFERENCES ""{r.Schema}"".""Parent"" (""Id"") ON DELETE CASCADE);
                  INSERT INTO ""{r.Other}"".""C"" VALUES (10, 1);");
        var before = r.Scalar($"SELECT '\"{r.Schema}\".\"Parent\"'::regclass::oid");

        Deploy(r, r.Json("VARCHAR(60)"));

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT '\"{r.Schema}\".\"Parent\"'::regclass::oid"), Is.Not.EqualTo(before), "setup: the table was rebuilt");
            Assert.That(r.Key("fk_other"), Is.EqualTo("1|1"), "the key is back, on the new table, validated");
            Assert.That(r.Scalar("SELECT confdeltype FROM pg_constraint WHERE conname = 'fk_other'"), Is.EqualTo("c"), "with its actions");
            Assert.That(() => r.Exec($@"INSERT INTO ""{r.Other}"".""C"" VALUES (11, 99);"),
                Throws.InstanceOf<PostgresException>().With.Property("SqlState").EqualTo("23503"), "and enforcing");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
        });
    }

    // A partitioned table's key is copied onto each partition under the same name; only the parent's is the one to drop and
    // restore. Dropping a copy fails ("cannot drop inherited constraint"), and after the parent's goes the copies are gone.
    [Test]
    public void AKeyFromAPartitionedTable_SurvivesARebuildOfTheTableItReferences()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""P"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL
                    CONSTRAINT fk_part REFERENCES ""{r.Schema}"".""Parent"" (""Id"")) PARTITION BY RANGE (""Id"");
                  CREATE TABLE ""{r.Other}"".""P1"" PARTITION OF ""{r.Other}"".""P"" FOR VALUES FROM (0) TO (100);
                  CREATE TABLE ""{r.Other}"".""P2"" PARTITION OF ""{r.Other}"".""P"" FOR VALUES FROM (100) TO (200);
                  INSERT INTO ""{r.Other}"".""P"" VALUES (10, 1), (150, 2);");
        var before = r.Scalar($"SELECT '\"{r.Schema}\".\"Parent\"'::regclass::oid");

        Deploy(r, r.Json("VARCHAR(60)"));

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT '\"{r.Schema}\".\"Parent\"'::regclass::oid"), Is.Not.EqualTo(before), "setup: the table was rebuilt");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM pg_constraint WHERE conname = 'fk_part' AND conparentid = 0 AND confrelid = '\"{r.Schema}\".\"Parent\"'::regclass"),
                Is.EqualTo("1"), "the key is back once, on the partitioned table, referencing the new table");
            Assert.That(() => r.Exec($@"INSERT INTO ""{r.Other}"".""P"" VALUES (160, 99);"),
                Throws.InstanceOf<PostgresException>().With.Property("SqlState").EqualTo("23503"), "and enforcing on every partition");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
        });
    }

    [Test]
    public void ANotValidKey_ComesBackNotValid()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL);
                  INSERT INTO ""{r.Other}"".""C"" VALUES (10, 99);
                  ALTER TABLE ""{r.Other}"".""C"" ADD CONSTRAINT fk_nv FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"") NOT VALID;");

        Deploy(r, r.Json("VARCHAR(60)"));

        Assert.That(r.Key("fk_nv"), Is.EqualTo("1|0"), "the key created over an orphan row comes back NOT VALID");
    }

    [Test]
    public void ADeclaredKeyLeftNotValid_IsRestoredNotValid_OverTheOrphanRowsItHad()
    {
        using var r = Seeded();
        Deploy(r, r.Json("VARCHAR(50)", child: true));
        r.Exec($@"ALTER TABLE ""{r.Schema}"".""Child"" DROP CONSTRAINT fk_child;
                  INSERT INTO ""{r.Schema}"".""Child"" VALUES (10, 99);
                  ALTER TABLE ""{r.Schema}"".""Child"" ADD CONSTRAINT fk_child FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"") NOT VALID;");

        Assert.DoesNotThrow(() => Deploy(r, r.Json("VARCHAR(60)", child: true)),
            "a declared key that omits Validated keeps what it had; re-added validated it failed on the orphan row");
        Assert.That(r.Key("fk_child"), Is.EqualTo("1|0"));
    }

    [Test]
    public void AnUndeclaredKeyThatCouldNotBeRestored_RefusesTheRebuildByName_BeforeAnythingChanges()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL CONSTRAINT fk_other REFERENCES ""{r.Schema}"".""Parent"" (""Id""));");
        var before = r.Scalar($"SELECT '\"{r.Schema}\".\"Parent\"'::regclass::oid");

        var ex = Assert.Catch(() => Deploy(r, r.Json("VARCHAR(60)", idType: "BIGINT")));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain("fk_other").And.Contain("the referenced columns to keep their current definition"));
            Assert.That(r.Scalar($"SELECT '\"{r.Schema}\".\"Parent\"'::regclass::oid"), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(r.Key("fk_other"), Is.EqualTo("1|1"), "and the key is where it was");
        });
    }

    [Test]
    public void AnUndeclaredKeyOnTheProductsOwnTable_IsDroppedAsTheInPlacePathWouldHaveDroppedIt()
    {
        using var r = Seeded();
        Deploy(r, r.Json("VARCHAR(50)", child: true));
        r.Exec($@"ALTER TABLE ""{r.Schema}"".""Child"" ADD CONSTRAINT fk_extra FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"");");

        Deploy(r, r.Json("VARCHAR(60)", child: true));

        Assert.Multiple(() =>
        {
            Assert.That(r.Key("fk_child"), Is.EqualTo("1|1"), "the declared key is back");
            Assert.That(r.Scalar("SELECT COUNT(*) FROM pg_constraint WHERE conname = 'fk_extra'"), Is.EqualTo("0"),
                "the undeclared one on the product's own table is dropped, as it would be without a rebuild");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Schema}'"), Is.EqualTo("0"));
        });
    }

    [Test]
    public void AKeyAnotherDeployRestoresFirst_DoesNotFailThisOne()
    {
        // Two deploys in one database both find the key missing and both add it: the second ADD fails on the name. Here
        // the "other deploy" adds it in an open transaction, so this deploy's ADD waits on its lock and then fails.
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL CONSTRAINT fk_other REFERENCES ""{r.Schema}"".""Parent"" (""Id""));");
        var parse = ForgeKindler.GetParseTableJsonScript(Platform.PostgreSQL);
        r.Exec("DO $t$\nDECLARE\n  table_json TEXT = '" + r.Json("VARCHAR(60)").Replace("'", "''") + "';\n  sql_script TEXT = '';\n  p_UpdateFillFactor BOOLEAN = FALSE;\nBEGIN\n" + parse + "\nEND $t$;");
        r.Exec($@"CALL ""SchemaSmith"".""RebuildTable""('{r.Schema}', 'Parent', FALSE);");
        Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("1"), "setup: the key is set aside");

        using var other = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        other.Open();
        other.ChangeDatabase(_mainDb);
        using (var begin = other.CreateCommand())
        {
            // The primary key goes back inside this transaction too: once it is committed, any deploy running in parallel in
            // the shared database restores the key, and this connection's own ADD would be the one to fail.
            begin.CommandText = $@"BEGIN; ALTER TABLE ""{r.Schema}"".""Parent"" ADD CONSTRAINT pk_parent PRIMARY KEY (""Id"");
                                  ALTER TABLE ""{r.Other}"".""C"" ADD CONSTRAINT fk_other FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"");";
            begin.ExecuteNonQuery();
        }
        var deploy = System.Threading.Tasks.Task.Run(() => RunTableQuenchProc(r.Conn.CreateCommand(), $$"""
[ { "Schema": "{{r.Other}}", "Name": "Unrelated", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]
""", productName: $"Unrelated_{r.Schema}"));
        System.Threading.Thread.Sleep(3000);
        using (var commit = other.CreateCommand())
        {
            commit.CommandText = "COMMIT";
            commit.ExecuteNonQuery();
        }

        Assert.DoesNotThrow(() => deploy.Wait(TimeSpan.FromMinutes(2)), "the key is back, so there is nothing for this deploy to fail on");
        Assert.Multiple(() =>
        {
            Assert.That(r.Key("fk_other"), Is.EqualTo("1|1"));
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
        });
    }

    // The same race on the declared add: a deploy that declares the key found it missing and added it in its one batch,
    // and another deploy's restore put it back between the look and the ADD, so the batch failed on the name.
    [Test]
    public void ADeclaredKeyAnotherDeployRestoresFirst_DoesNotFailTheDeployThatDeclaresIt()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL CONSTRAINT fk_other REFERENCES ""{r.Schema}"".""Parent"" (""Id""));");
        var parse = ForgeKindler.GetParseTableJsonScript(Platform.PostgreSQL);
        r.Exec("DO $t$\nDECLARE\n  table_json TEXT = '" + r.Json("VARCHAR(60)").Replace("'", "''") + "';\n  sql_script TEXT = '';\n  p_UpdateFillFactor BOOLEAN = FALSE;\nBEGIN\n" + parse + "\nEND $t$;");
        r.Exec($@"CALL ""SchemaSmith"".""RebuildTable""('{r.Schema}', 'Parent', FALSE);");
        Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("1"), "setup: the key is set aside");

        using var other = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        other.Open();
        other.ChangeDatabase(_mainDb);
        using (var begin = other.CreateCommand())
        {
            begin.CommandText = $@"BEGIN; ALTER TABLE ""{r.Schema}"".""Parent"" ADD CONSTRAINT pk_parent PRIMARY KEY (""Id"");
                                  ALTER TABLE ""{r.Other}"".""C"" ADD CONSTRAINT fk_other FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"");";
            begin.ExecuteNonQuery();
        }
        var deployPid = r.Scalar("SELECT pg_backend_pid()");
        var deploy = System.Threading.Tasks.Task.Run(() => RunTableQuenchProc(r.Conn.CreateCommand(), $$"""
[ { "Schema": "{{r.Other}}", "Name": "C",
    "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "ParentId", "DataType": "INT", "Nullable": true } ],
    "ForeignKeys": [ { "Name": "fk_other", "Columns": "ParentId", "RelatedTableSchema": "{{r.Schema}}", "RelatedTable": "Parent", "RelatedColumns": "Id" } ] } ]
""", productName: $"Declares_{r.Schema}"));
        // Commit only once the deploy's ADD is waiting on the open transaction's lock: it has looked, and found no key.
        using var poll = other.CreateCommand();
        // This deploy's own wait: another test's deploy restoring set-aside keys can be queued on the same table.
        poll.CommandText = $@"SELECT COUNT(*) FROM pg_locks WHERE NOT granted AND pid = {deployPid} AND relation = '""{r.Other}"".""C""'::regclass";
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (Convert.ToInt64(poll.ExecuteScalar()) == 0 && !deploy.IsCompleted && waiting.Elapsed < TimeSpan.FromSeconds(60))
            System.Threading.Thread.Sleep(100);
        Assert.That(deploy.IsCompleted, Is.False, "setup: the deploy should be waiting on the other transaction's lock" + (deploy.Exception == null ? "" : ": " + deploy.Exception.GetBaseException().Message));
        using (var commit = other.CreateCommand())
        {
            commit.CommandText = "COMMIT";
            commit.ExecuteNonQuery();
        }

        Assert.DoesNotThrow(() => deploy.Wait(TimeSpan.FromMinutes(2)), "the declared key is there, so there is nothing for this deploy to fail on");
        Assert.Multiple(() =>
        {
            Assert.That(r.Key("fk_other"), Is.EqualTo("1|1"));
            Assert.That(r.Scalar("SELECT COUNT(*) FROM pg_constraint WHERE contype = 'f' AND conname = 'fk_other'"), Is.EqualTo("1"), "once");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
        });
    }

    [Test]
    public void AKeySetAsideByARunThatStoppedBeforeTheForeignKeyPass_IsRestoredByTheNextRun()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL CONSTRAINT fk_other REFERENCES ""{r.Schema}"".""Parent"" (""Id""));");
        var parse = ForgeKindler.GetParseTableJsonScript(Platform.PostgreSQL);
        r.Exec("DO $t$\nDECLARE\n  table_json TEXT = '" + r.Json("VARCHAR(60)").Replace("'", "''") + "';\n  sql_script TEXT = '';\n  p_UpdateFillFactor BOOLEAN = FALSE;\nBEGIN\n" + parse + "\nEND $t$;");
        r.Exec($@"CALL ""SchemaSmith"".""RebuildTable""('{r.Schema}', 'Parent', FALSE);");
        Assert.That(r.Scalar("SELECT COUNT(*) FROM pg_constraint WHERE conname = 'fk_other'"), Is.EqualTo("0"), "setup: the run stopped with the key set aside");

        // Another product deploys before this one runs again: the rebuilt table has no primary key yet, so the key
        // cannot come back -- and that must not fail a deploy that has nothing to do with it.
        Assert.DoesNotThrow(() => RunTableQuenchProc(r.Conn.CreateCommand(), $$"""
[ { "Schema": "{{r.Other}}", "Name": "Unrelated", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]
""", productName: $"Unrelated_{r.Schema}"));
        Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("1"), "and the key waits");

        Deploy(r, r.Json("VARCHAR(60)"));

        Assert.Multiple(() =>
        {
            Assert.That(r.Key("fk_other"), Is.EqualTo("1|1"));
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
        });
    }

    // A deploy reads the set-aside records once; another deploy can clear one after that -- restored and then dropped as a
    // key its product removed. The first one then added the key again from its own copy and undid the removal. The other
    // session clears the record and holds the table, so this deploy has read the record and waits to act on it.
    [Test]
    public void ARecordClearedWhileAnotherDeployWaitsToActOnIt_IsNotRestoredByThatDeploy()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL);");
        var deployPid = r.Scalar("SELECT pg_backend_pid()");

        using var holder = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        holder.Open();
        holder.ChangeDatabase(_mainDb);
        using var holderCmd = holder.CreateCommand();
        // Other fixtures deploy into this database alongside this one, and any deploy restores any record, so one can take
        // the record before this session clears it. Clearing it first (holding its row) before locking the table cannot
        // deadlock with such a deploy; one that got there first leaves nothing to clear, and the setup goes again.
        var cleared = 0;
        for (var attempt = 0; attempt < 5 && cleared == 0; attempt++)
        {
            r.Exec($@"ALTER TABLE ""{r.Other}"".""C"" DROP CONSTRAINT IF EXISTS fk_cleared;
                      INSERT INTO ""SchemaSmith"".""RebuildSetAsideForeignKeys"" (""ChildSchema"", ""ChildTable"", ""KeyName"", ""ParentSchema"", ""ParentTable"", ""Definition"", ""WasTrusted"", ""Declared"")
                      VALUES ('{r.Other}', 'C', 'fk_cleared', '{r.Schema}', 'Parent', 'FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"")', TRUE, FALSE);");
            holderCmd.CommandText = "BEGIN";
            holderCmd.ExecuteNonQuery();
            holderCmd.CommandText = $@"DELETE FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}' AND ""KeyName"" = 'fk_cleared'";
            cleared = holderCmd.ExecuteNonQuery();
            if (cleared != 0) continue;
            holderCmd.CommandText = "ROLLBACK";
            holderCmd.ExecuteNonQuery();
        }
        Assert.That(cleared, Is.EqualTo(1), "setup: this session clears the record (other deploys kept restoring it first)");
        holderCmd.CommandText = $@"LOCK TABLE ""{r.Other}"".""C"" IN ACCESS EXCLUSIVE MODE";
        holderCmd.ExecuteNonQuery();

        var deploy = System.Threading.Tasks.Task.Run(() => RunTableQuenchProc(r.Conn.CreateCommand(), $$"""
[ { "Schema": "{{r.Schema}}", "Name": "Unrelated", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]
""", productName: $"Unrelated_{r.Schema}"));
        holderCmd.CommandText = $"SELECT COUNT(*) FROM pg_stat_activity WHERE pid = {deployPid} AND wait_event_type = 'Lock'";
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (Convert.ToInt64(holderCmd.ExecuteScalar()) == 0 && !deploy.IsCompleted && waiting.Elapsed < TimeSpan.FromSeconds(60))
            System.Threading.Thread.Sleep(50);
        var setupWaited = !deploy.IsCompleted;
        holderCmd.CommandText = "COMMIT";
        holderCmd.ExecuteNonQuery();

        Assert.That(setupWaited, Is.True, "setup: the deploy should be waiting on the other session" + (deploy.Exception == null ? "" : ": " + deploy.Exception.GetBaseException().Message));
        Assert.DoesNotThrow(() => deploy.Wait(TimeSpan.FromMinutes(2)));
        Assert.That(r.Scalar($@"SELECT COUNT(*) FROM pg_constraint WHERE contype = 'f' AND conname = 'fk_cleared' AND conrelid = '""{r.Other}"".""C""'::regclass"),
            Is.EqualTo("0"), "a record cleared before this deploy acted on it is not restored by it");
    }
}
