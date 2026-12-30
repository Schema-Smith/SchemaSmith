// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Linq;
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
        public readonly string Pid;
        private readonly string _connectionString, _db;
        public readonly string Schema = $"rbk_{Guid.NewGuid().ToString("N")[..8]}";
        public string Other => Schema + "_x";

        public Run(string connectionString, string db)
        {
            Conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(connectionString);
            Conn.Open();
            Conn.ChangeDatabase(db);
            (_connectionString, _db, Pid) = (connectionString, db, Scalar("SELECT pg_backend_pid()"));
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
            $"FROM pg_constraint con WHERE con.contype = 'f' AND con.conname = '{name}' AND con.connamespace IN (SELECT oid FROM pg_namespace WHERE nspname IN ('{Schema}', '{Other}'))");

        private string CleanUp => $@"DROP SCHEMA IF EXISTS ""{Other}"" CASCADE; DROP SCHEMA IF EXISTS ""{Schema}"" CASCADE;
                    DELETE FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" IN ('{Schema}', '{Other}');";

        public void Dispose()
        {
            try
            {
                Exec("ROLLBACK"); // a failed test's open transaction would take the clean-up with it
                Exec(CleanUp + RebuildSetAsideLock.ReleaseSql(Platform.PostgreSQL));
                Conn.Dispose();
            }
            catch (NpgsqlException)
            {
                // A failed test can leave this session in the middle of a statement or a failed transaction, holding the
                // set-aside lock, which every later test in the database would then wait for.
                using var other = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
                other.Open();
                other.ChangeDatabase(_db);
                using var cmd = other.CreateCommand();
                cmd.CommandText = $"SELECT pg_terminate_backend({Pid})";
                cmd.ExecuteNonQuery();
                Abandon();
                cmd.CommandText = CleanUp;
                cmd.ExecuteNonQuery();
                throw;
            }
        }

        // A session ended under the deploy, as a killed deploy's is: whatever it held goes with it, and the pool forgets it.
        public void Abandon()
        {
            NpgsqlConnection.ClearPool((NpgsqlConnection)Conn);
            try { Conn.Dispose(); } catch (NpgsqlException) { /* already ended */ }
        }

        // The set-aside lock modes this session holds.
        public string LockModes() => Scalar("SELECT COALESCE(string_agg(mode, ',' ORDER BY mode), 'none') FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid() " +
                                            "AND objsubid = 2 AND classid::int = hashtext('SchemaSmith:RebuildSetAside') AND objid::int = 0");

        // The deploy's table passes up to and through the index pass, as SchemaQuench runs them, and not the foreign-key pass.
        // The deploy's foreign-key pass alone, over the package's parsed tables, as SchemaQuench runs it.
        public void ForeignKeyPass(string json, bool whatIf) =>
            Exec("DO $t$\nDECLARE\n  table_json TEXT = '" + json.Replace("'", "''") + "';\n  sql_script TEXT = '';\n  p_UpdateFillFactor BOOLEAN = FALSE;\nBEGIN\n" +
                 ForgeKindler.GetParseTableJsonScript(Platform.PostgreSQL) + "\n  CALL \"SchemaSmith\".\"ForeignKeyQuench\"(" + (whatIf ? "TRUE" : "FALSE") + ", 'OFF');\nEND $t$;");

        // The whole table deploy, in this session's open transaction.
        public void ForeignKeyPassAfterRebuild(string json, string productName) =>
            Exec($"CALL \"SchemaSmith\".\"TableQuench\"(p_ProductName := '{productName}', p_TableDefinitions := '{json.Replace("'", "''")}')");

        public void DeployShortOfTheForeignKeyPass(string json, string productName)
        {
            var parse = ForgeKindler.GetParseTableJsonScript(Platform.PostgreSQL);
            Exec("DO $t$\nDECLARE\n  table_json TEXT = '" + json.Replace("'", "''") + "';\n  sql_script TEXT = '';\n  p_UpdateFillFactor BOOLEAN = FALSE;\nBEGIN\n" + parse + @"
  CALL ""SchemaSmith"".""ValidateTableOwnership""('" + productName + @"', FALSE);
  CALL ""SchemaSmith"".""ExpressionMapAdopt""(FALSE);
  CALL ""SchemaSmith"".""PartitionVerify""(FALSE);
  CALL ""SchemaSmith"".""MissingTableAndColumnQuench""(FALSE, 'OFF');
  CALL ""SchemaSmith"".""ModifiedTableQuench""(p_DestructiveChangePolicy := 'allow', p_WhatIf := FALSE, p_DropUnknownIndexes := FALSE, p_DropTablesRemovedFromProduct := FALSE);
  CALL ""SchemaSmith"".""MissingIndexesAndConstraintsQuench""(FALSE, 'OFF');
END $t$;");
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

    // The same rule for everything else the rebuilt table would come without: a drop setting off keeps the object, and the
    // rebuild took it without a word.
    [TestCase("check constraint", "DropCheckConstraintsRemovedFromProduct", "ALTER TABLE {0} ADD CONSTRAINT kept_here CHECK (\"Id\" > 0)")]
    [TestCase("foreign key", "DropForeignKeysRemovedFromProduct", "ALTER TABLE {0} ADD CONSTRAINT kept_here FOREIGN KEY (\"Id\") REFERENCES {0} (\"Id\")")]
    [TestCase("exclude constraint", "DropExcludeConstraintsRemovedFromProduct", "ALTER TABLE {0} ADD CONSTRAINT kept_here EXCLUDE USING btree (\"Val\" WITH =)")]
    [TestCase("statistics", "DropStatisticsRemovedFromProduct", "CREATE STATISTICS {1}.kept_here ON \"Id\", \"Val\" FROM {0}")]
    public void AnObjectThePackageDoesNotDeclareAndTheDeployKeeps_RefusesTheRebuildByName(string kind, string setting, string create)
    {
        using var r = Seeded();
        r.Exec(string.Format(create, $"\"{r.Schema}\".\"Parent\"", $"\"{r.Schema}\""));
        string Count() => r.Scalar($"SELECT (SELECT COUNT(*) FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE n.nspname = '{r.Schema}' AND conname = 'kept_here') " +
                                   $"+ (SELECT COUNT(*) FROM pg_statistic_ext s JOIN pg_namespace n ON n.oid = s.stxnamespace WHERE n.nspname = '{r.Schema}' AND stxname = 'kept_here')");
        Assert.That(Count(), Is.EqualTo("1"), "setup");
        var before = Oid(r);
        var json = r.Json("VARCHAR(60)");
        var kept = json.Replace("\"Name\": \"Parent\",", $"\"Name\": \"Parent\", \"{setting}\": false,");
        Assert.That(kept, Is.Not.EqualTo(json), "setup");

        // An exclude constraint has an index, which the index rule would refuse first.
        var ex = Assert.Catch(() => Deploy(r, kept, dropUnknownIndexes: true));
        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"{kind} kept_here").And.Contain("Table rebuild refused").And.Contain(setting));
            Assert.That(Oid(r), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(Count(), Is.EqualTo("1"), "and the object is still there");
        });

        Deploy(r, json, dropUnknownIndexes: true);
        Assert.Multiple(() =>
        {
            Assert.That(Oid(r), Is.Not.EqualTo(before), "with the setting on the rebuild runs");
            Assert.That(Count(), Is.EqualTo("0"), "and the object is dropped, as it is in place");
        });
    }

    // An in-place change leaves the sequence options a package does not declare; the rebuilt table came with the defaults.
    [TestCase("GENERATED BY DEFAULT AS IDENTITY", "INCREMENT BY 10 MINVALUE 5 MAXVALUE 500 START WITH 15 CACHE 7 CYCLE", "10|5|500|15|7|True", "35")]
    [TestCase("GENERATED ALWAYS AS IDENTITY", "INCREMENT BY -3 START WITH -1", "-3|-2147483648|-1|-1|1|False", "-7")]
    [TestCase("GENERATED BY DEFAULT AS IDENTITY(INCREMENT BY 4)", "INCREMENT BY 4 CACHE 9", "4|1|2147483647|1|9|False", "9")]
    [TestCase("serial", "INCREMENT BY 5 CACHE 3", "5|1|2147483647|1|3|False", "11")]
    public void SequenceOptionsThePackageDoesNotDeclare_SurviveARebuild(string generated, string options, string expected, string next)
    {
        using var r = new Run(_connectionString, _mainDb);
        var serial = generated == "serial";
        string Json(string valType) => r.Json(valType, idType: serial ? "serial" : "INT")
            .Replace("\"Name\": \"Id\",", serial ? "\"Name\": \"Id\"," : $"\"Name\": \"Id\", \"Generated\": \"{generated}\",");
        Deploy(r, Json("VARCHAR(50)"));
        string Sequence() => r.Scalar($"SELECT pg_get_serial_sequence('\"{r.Schema}\".\"Parent\"', 'Id')");
        var sequence = Sequence();
        var reset = options.StartsWith("INCREMENT BY -") ? " NO MINVALUE NO MAXVALUE" : "";
        r.Exec($"ALTER SEQUENCE {sequence} {options}{reset} RESTART");
        r.Exec($@"INSERT INTO ""{r.Schema}"".""Parent"" (""Val"") VALUES ('a')");
        r.Exec($@"INSERT INTO ""{r.Schema}"".""Parent"" (""Val"") VALUES ('b')");
        // CACHE hands a session values ahead of the stored position, which a rebuild restores; step past them.
        r.Exec($"SELECT setval('{sequence}', (SELECT MAX(\"Id\") FILTER (WHERE \"Val\" = 'b') FROM \"{r.Schema}\".\"Parent\"))");
        var before = Oid(r);

        Deploy(r, Json("VARCHAR(60)"));

        Assert.That(Oid(r), Is.Not.EqualTo(before), "setup: the table was rebuilt");
        Assert.That(Sequence(), Is.EqualTo(sequence));
        Assert.That(r.Scalar($"SELECT concat_ws('|', seqincrement, seqmin, seqmax, seqstart, seqcache, CASE WHEN seqcycle THEN 'True' ELSE 'False' END) FROM pg_sequence WHERE seqrelid = '{sequence}'::regclass"),
            Is.EqualTo(expected));
        r.Exec($@"INSERT INTO ""{r.Schema}"".""Parent"" (""Val"") VALUES ('c')");
        Assert.That(r.Scalar($@"SELECT ""Id"" FROM ""{r.Schema}"".""Parent"" WHERE ""Val"" = 'c'"), Is.EqualTo(next));
    }

    // The replacement was built without them, so the column kept differing from its declaration and every deploy rebuilt it.
    [Test]
    public void DeclaredColumnStorageAndCompression_AreOnTheRebuiltTable_AndTheNextDeployRebuildsNothing()
    {
        using var r = Seeded();
        var pg14 = int.Parse(r.Scalar("SHOW server_version_num")!) >= 140000;
        var json = r.Json("TEXT").Replace("\"Name\": \"Val\",", "\"Name\": \"Val\", \"Storage\": \"EXTERNAL\"," + (pg14 ? " \"Compression\": \"pglz\"," : ""));
        var before = Oid(r);

        Deploy(r, json);

        var rebuilt = Oid(r);
        Assert.Multiple(() =>
        {
            Assert.That(rebuilt, Is.Not.EqualTo(before), "setup: the table was rebuilt");
            Assert.That(ValStorage(r), Is.EqualTo(pg14 ? "e|pglz" : "e|DEFAULT"));
        });
        Deploy(r, json);
        Assert.That(Oid(r), Is.EqualTo(rebuilt), "nothing is left to change, so nothing is rebuilt");
    }

    [Test]
    public void UndeclaredColumnStorageAndCompression_SurviveARebuild()
    {
        using var r = Seeded();
        var pg14 = int.Parse(r.Scalar("SHOW server_version_num")!) >= 140000;
        r.Exec($@"ALTER TABLE ""{r.Schema}"".""Parent"" ALTER COLUMN ""Val"" SET STORAGE MAIN");
        if (pg14) r.Exec($@"ALTER TABLE ""{r.Schema}"".""Parent"" ALTER COLUMN ""Val"" SET COMPRESSION pglz");
        var before = Oid(r);

        Deploy(r, r.Json("VARCHAR(60)"));

        Assert.Multiple(() =>
        {
            Assert.That(Oid(r), Is.Not.EqualTo(before), "setup: the table was rebuilt");
            Assert.That(ValStorage(r), Is.EqualTo(pg14 ? "m|pglz" : "m|DEFAULT"));
        });
        // A type that has no such storage takes none of it.
        Assert.DoesNotThrow(() => Deploy(r, r.Json("INT").Replace("\"Name\": \"Val\",", "\"Name\": \"Num\",")));
    }

    private static string ValStorage(Run r) => r.Scalar(
        $"SELECT attstorage::text || '|' || \"SchemaSmith\".\"ColumnCompression\"(attrelid, attnum) FROM pg_attribute WHERE attrelid = '\"{r.Schema}\".\"Parent\"'::regclass AND attname = 'Val'");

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

    // NonParallelizable: between its rebuild and its foreign-key pass its NOT VALID row sits in the shared table over an
    // orphan row, and another fixture's deploy into the same database would read it as left by a stopped run.
    [Test]
    [NonParallelizable]
    public void ANotValidKey_ComesBackNotValid()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL);
                  INSERT INTO ""{r.Other}"".""C"" VALUES (10, 99);
                  ALTER TABLE ""{r.Other}"".""C"" ADD CONSTRAINT fk_nv FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"") NOT VALID;");

        Deploy(r, r.Json("VARCHAR(60)"));

        Assert.That(r.Key("fk_nv"), Is.EqualTo("1|0"), "the key created over an orphan row comes back NOT VALID");
    }

    // NonParallelizable: between its rebuild and its foreign-key pass its NOT VALID row sits in the shared table over an
    // orphan row, and another fixture's deploy into the same database would read it as left by a stopped run.
    [Test]
    [NonParallelizable]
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

    // A key a stopped run set aside was put back by the next run from the record's parts, which had no place for the
    // columns an ON DELETE SET NULL or SET DEFAULT names (PostgreSQL 15). It came back setting every key column, where it had
    // set only those.
    // NonParallelizable: the stopped run's row sits in the shared table over a parent that already has its primary key, and
    // another fixture's deploy into the same database would restore it first, in that deploy's log rather than this one's.
    [Test]
    [NonParallelizable]
    public void AKeyThatSetsSomeColumnsOnDelete_IsRestoredByTheNextRun_SettingOnlyThose()
    {
        using var r = Seeded();
        if (Convert.ToInt32(r.Scalar("SELECT current_setting('server_version_num')")) < 150000)
            Assert.Ignore("ON DELETE SET NULL (columns) arrived in PostgreSQL 15.");
        r.Exec($@"CREATE TABLE ""{r.Other}"".""S"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL, ""Note"" INT NULL,
                  CONSTRAINT fk_s FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"") ON DELETE SET NULL (""ParentId""));");
        var before = r.Scalar("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'fk_s'");
        // The run that stops is a session of its own, ended after its rebuild: the next run restores the key from the record.
        NpgsqlConnection.ClearAllPools();
        var stopped = new Run(_connectionString, _mainDb);
        var pid = stopped.Scalar("SELECT pg_backend_pid()");
        stopped.DeployShortOfTheForeignKeyPass(r.Json("VARCHAR(60)"), _productName);
        r.Exec($"SELECT pg_terminate_backend({pid})");
        stopped.Abandon();
        r.Exec($@"DROP SCHEMA IF EXISTS ""{stopped.Other}"" CASCADE; DROP SCHEMA IF EXISTS ""{stopped.Schema}"" CASCADE;");
        Assert.That(r.Scalar("SELECT COUNT(*) FROM pg_constraint WHERE conname = 'fk_s'"), Is.EqualTo("0"), "setup: the run stopped with the key set aside");

        var log = Notices(r.Conn, () => Deploy(r, r.Json("VARCHAR(60)")));
        Assert.That(log, Does.Contain("fk_s (recorded by an earlier run)"), "setup: the next run restored the key from its record");

        Assert.That(r.Scalar("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'fk_s'"), Is.EqualTo(before), "the key came back changed");
    }

    // ---- a deploy still running ---------------------------------------------------------------------------------------
    // Between a rebuild and its own foreign-key pass, the keys it set aside are in the shared table. Another product's deploy
    // into the same database read them as a stopped run's: it put them back validated, as it puts back any record it did not
    // write, or stopped on a row the key does not hold for, and the deploy that set them aside then found them there and said
    // nothing. They are now that deploy's to put back.

    private static string Notices(IDbConnection conn, Action act)
    {
        var lines = new System.Collections.Generic.List<string>();
        void Collect(object _, NpgsqlNoticeEventArgs e) { lock (lines) lines.Add(e.Notice.MessageText); }
        var npgsql = (NpgsqlConnection)conn;
        npgsql.Notice += Collect;
        try { act(); }
        finally { npgsql.Notice -= Collect; }
        return string.Join(" | ", lines);
    }

    private static string Waiting(Run r, string pid, string token) => Sorted(r.Scalar(
        $@"SELECT string_agg(""ObjectName"", ',' ORDER BY ""ObjectName"") FROM ""SchemaSmith"".""ChangeAudit"" WHERE ""SessionId"" = {pid} AND ""ActionType"" = 'waiting' AND ""ObjectName"" LIKE '%{token}%'"));

    // In ordinal order, whatever the database's collation.
    private static string Sorted(string list) => list == null ? null : string.Join(",", list.Split(',').OrderBy(n => n, StringComparer.Ordinal));

    private static string OtherProductsTable(Run r) => $$"""
[ { "Schema": "{{r.Other}}", "Name": "Unrelated", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]
""";

    // Plain tests over one body rather than test cases: [NonParallelizable] on a parameterized method did not keep its cases
    // out of the parallel group, and another fixture's deploy into the same database could act on the records first.
    [Test]
    [NonParallelizable]
    public void KeysADeployStillRunningSetAside_AreLeftToIt_AndComeBackAsTheyWere_OverARowTheKeyDoesNotHoldFor() => KeysADeployStillRunningSetAside_AreLeftToIt_AndComeBackAsTheyWere(true);

    [Test]
    [NonParallelizable]
    public void KeysADeployStillRunningSetAside_AreLeftToIt_AndComeBackAsTheyWere_OverRowsTheKeyHoldsFor() => KeysADeployStillRunningSetAside_AreLeftToIt_AndComeBackAsTheyWere(false);

    private void KeysADeployStillRunningSetAside_AreLeftToIt_AndComeBackAsTheyWere(bool violatingRow)
    {
        NpgsqlConnection.ClearAllPools(); // no idle session of another test holds the lock
        using var r = Seeded();
        Deploy(r, r.Json("VARCHAR(50)", child: true));
        r.Exec($@"ALTER TABLE ""{r.Schema}"".""Child"" DROP CONSTRAINT fk_child;
                  INSERT INTO ""{r.Schema}"".""Child"" VALUES (10, {(violatingRow ? 99 : 1)});
                  ALTER TABLE ""{r.Schema}"".""Child"" ADD CONSTRAINT fk_child FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"") NOT VALID;
                  CREATE TABLE ""{r.Other}"".""Y"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL); INSERT INTO ""{r.Other}"".""Y"" VALUES (1, 2);
                  ALTER TABLE ""{r.Other}"".""Y"" ADD CONSTRAINT fk_y FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"") NOT VALID;");
        // This deploy rebuilds the table and is still running: past its index pass, short of its foreign-key pass.
        r.DeployShortOfTheForeignKeyPass(r.Json("VARCHAR(60)", child: true), _productName);
        Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" IN ('{r.Schema}', '{r.Other}')"), Is.EqualTo("2"), "setup: two keys set aside");
        Assert.That(r.LockModes(), Is.EqualTo("ShareLock"), "setup: the deploy holds the lock until its foreign-key pass");

        var expectedWaiting = Sorted($"{r.Other}.Y.fk_y,{r.Schema}.Child.fk_child");
        using (var other = new Run(_connectionString, _mainDb))
        {
            var otherPid = other.Scalar("SELECT pg_backend_pid()");
            // A preview of another product sees what the deploy would do, and takes nothing.
            var preview = Notices(other.Conn, () => other.ForeignKeyPass(OtherProductsTable(other), whatIf: true));
            Assert.Multiple(() =>
            {
                Assert.That(preview, Does.Contain($"Foreign key {r.Other}.Y.fk_y waits: the deploy that set it aside while rebuilding a table is still running"));
                Assert.That(Waiting(other, otherPid, r.Schema), Is.EqualTo(expectedWaiting), "the preview records each key as waiting");
                Assert.That(other.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""ChangeAudit"" WHERE ""SessionId"" = {otherPid} AND ""ActionType"" = 'wouldCreate' AND ""ObjectName"" LIKE '%{r.Schema}%'"),
                    Is.EqualTo("0"), "and as nothing it would put back");
                Assert.That(other.LockModes(), Is.EqualTo("none"), "a preview takes no lock");
            });
            other.Exec($@"DELETE FROM ""SchemaSmith"".""ChangeAudit"" WHERE ""SessionId"" = {otherPid}");

            string log = null;
            Assert.DoesNotThrow(() => log = Notices(other.Conn, () => RunTableQuenchProc(other.Conn.CreateCommand(), OtherProductsTable(other), productName: $"Unrelated_{r.Schema}")),
                "another product's deploy does not stop on keys a deploy still running set aside");
            Assert.Multiple(() =>
            {
                Assert.That(log, Does.Contain($"Foreign key {r.Schema}.Child.fk_child waits: the deploy that set it aside while rebuilding a table is still running, and puts it back itself; if that deploy stops first, the next deploy does"));
                Assert.That(Waiting(other, otherPid, r.Schema), Is.EqualTo(expectedWaiting), "each key it left is recorded as waiting, for the run's summary");
                Assert.That(r.Scalar("SELECT COUNT(*) FROM pg_constraint WHERE contype = 'f' AND conname IN ('fk_child', 'fk_y') AND connamespace IN " +
                                     $"('\"{r.Schema}\"'::regnamespace, '\"{r.Other}\"'::regnamespace)"), Is.EqualTo("0"), "it put none of them back");
                Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" IN ('{r.Schema}', '{r.Other}')"), Is.EqualTo("2"), "and their records are untouched");
                Assert.That(other.LockModes(), Is.EqualTo("none"), "its foreign-key pass released what it tried");
            });
        }

        r.ForeignKeyPass(r.Json("VARCHAR(60)", child: true), whatIf: false);

        Assert.Multiple(() =>
        {
            Assert.That(r.Key("fk_child"), Is.EqualTo("1|0"), "the declared key is back NOT VALID, as it was");
            Assert.That(r.Key("fk_y"), Is.EqualTo("1|0"), "the DBA's key is back NOT VALID, as it was");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" IN ('{r.Schema}', '{r.Other}')"), Is.EqualTo("0"));
            Assert.That(r.LockModes(), Is.EqualTo("none"), "the deploy's foreign-key pass released its lock");
        });
    }

    // Another product declares the key, on its own table, that references the table this deploy rebuilds. While this deploy
    // was still running, the other product's deploy found its declared key missing and added it: validated whatever it had
    // been, or, over a row the key had tolerated, stopping on a false "existing rows violate it" error, while this deploy went on to put
    // it back itself. The declared key is now left to the deploy that set it aside, as the records are.
    // Plain tests over one body rather than test cases: [NonParallelizable] on a parameterized method did not keep its cases
    // out of the parallel group, and another fixture's deploy into the same database could act on the records first.
    [Test]
    [NonParallelizable]
    public void ADeclaredKeyADeployStillRunningSetAside_IsLeftToIt_AValidatedKey() => ADeclaredKeyADeployStillRunningSetAside_IsLeftToIt(false);

    [Test]
    [NonParallelizable]
    public void ADeclaredKeyADeployStillRunningSetAside_IsLeftToIt_ANotValidKeyOverARowItDoesNotHoldFor() => ADeclaredKeyADeployStillRunningSetAside_IsLeftToIt(true);

    private void ADeclaredKeyADeployStillRunningSetAside_IsLeftToIt(bool notValid)
    {
        NpgsqlConnection.ClearAllPools(); // no idle session of another test holds the lock
        using var r = Seeded();
        var owner = $"Owner_{r.Schema}";
        var childJson = $$"""
[ { "Schema": "{{r.Other}}", "Name": "C",
    "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "ParentId", "DataType": "INT", "Nullable": true } ],
    "ForeignKeys": [ { "Name": "fk_other", "Columns": "ParentId", "RelatedTableSchema": "{{r.Schema}}", "RelatedTable": "Parent", "RelatedColumns": "Id" } ] } ]
""";
        using var other = new Run(_connectionString, _mainDb);
        RunTableQuenchProc(other.Conn.CreateCommand(), childJson, productName: owner);
        r.Exec($@"INSERT INTO ""{r.Other}"".""C"" VALUES (1, 1);");
        if (notValid)
            r.Exec($@"ALTER TABLE ""{r.Other}"".""C"" DROP CONSTRAINT fk_other; INSERT INTO ""{r.Other}"".""C"" VALUES (2, 99);
                      ALTER TABLE ""{r.Other}"".""C"" ADD CONSTRAINT fk_other FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"") NOT VALID;");
        var before = r.Key("fk_other");
        Assert.That(before, Is.EqualTo(notValid ? "1|0" : "1|1"), "setup: the key's state");

        // This deploy rebuilds the parent and is still running: past its index pass, short of its foreign-key pass.
        r.DeployShortOfTheForeignKeyPass(r.Json("VARCHAR(60)"), _productName);
        Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("1"), "setup: the key is set aside");
        Assert.That(r.LockModes(), Is.EqualTo("ShareLock"), "setup: the deploy holds the lock until its foreign-key pass");

        string log = null;
        Assert.DoesNotThrow(() => log = Notices(other.Conn, () => RunTableQuenchProc(other.Conn.CreateCommand(), childJson, productName: owner)),
            "the product that declares the key does not stop on it");
        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Contain($"Foreign key {r.Other}.C.fk_other waits: the deploy that set it aside while rebuilding a table is still running"));
            Assert.That(log, Does.Not.Contain($"Add missing foreign key {r.Other}.C.fk_other"));
            Assert.That(r.Key("fk_other"), Is.Null, "the declaring deploy did not add it");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("1"), "its record is untouched");
            Assert.That(other.LockModes(), Is.EqualTo("none"));
        });

        r.ForeignKeyPass(r.Json("VARCHAR(60)"), whatIf: false);
        Assert.Multiple(() =>
        {
            Assert.That(r.Key("fk_other"), Is.EqualTo(before), "the deploy that set it aside put it back as it was");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
            Assert.That(r.LockModes(), Is.EqualTo("none"));
        });
    }

    // A deploy killed between its rebuild and its foreign-key pass: its session, and the lock with it, are gone, so the next
    // deploy puts its keys back. A record it did not write comes back validated, as any such record does.
    [Test]
    [NonParallelizable]
    public void KeysADeployKilledBeforeItsForeignKeyPassSetAside_AreRestoredByTheNextDeploy()
    {
        NpgsqlConnection.ClearAllPools();
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""Y"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL CONSTRAINT fk_y REFERENCES ""{r.Schema}"".""Parent"" (""Id"") ON DELETE CASCADE);
                  INSERT INTO ""{r.Other}"".""Y"" VALUES (1, 2);");
        var killed = new Run(_connectionString, _mainDb);
        var pid = killed.Scalar("SELECT pg_backend_pid()");
        killed.DeployShortOfTheForeignKeyPass(r.Json("VARCHAR(60)"), _productName);
        Assert.That(killed.LockModes(), Is.EqualTo("ShareLock"), "setup: the deploy holds the lock");
        r.Exec($"SELECT pg_terminate_backend({pid})");
        killed.Abandon();
        // The killed session's own schemas go with the test; they are not this run's.
        r.Exec($@"DROP SCHEMA IF EXISTS ""{killed.Other}"" CASCADE; DROP SCHEMA IF EXISTS ""{killed.Schema}"" CASCADE;");

        using (var other = new Run(_connectionString, _mainDb))
        {
            var otherPid = other.Scalar("SELECT pg_backend_pid()");
            var log = Notices(other.Conn, () => RunTableQuenchProc(other.Conn.CreateCommand(), OtherProductsTable(other), productName: $"Unrelated_{r.Schema}"));
            Assert.Multiple(() =>
            {
                Assert.That(log, Does.Contain($"Restoring foreign key {r.Other}.Y.fk_y (recorded by an earlier run)"));
                Assert.That(Waiting(other, otherPid, r.Schema), Is.Null, "nothing waits on a deploy that has ended");
            });
        }

        Assert.Multiple(() =>
        {
            Assert.That(r.Key("fk_y"), Is.EqualTo("1|1"), "the key is back");
            Assert.That(r.Scalar("SELECT confdeltype::text FROM pg_constraint WHERE conname = 'fk_y'"), Is.EqualTo("c"), "as it was recorded");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
        });
    }

    // A deploy killed between its rebuild and its foreign-key pass leaves its records to the next deploy, which puts every
    // key back validated and enforced. A key recorded NOT VALID (or, on 18, NOT ENFORCED, which is
    // not validated either) comes back stronger than it was: the next deploy says so, naming the state it had, the state it
    // has now, and statements that give it the state it had; its summary row carries its own reason. A validated key comes
    // back as it was, with no warning. Plain tests rather than test cases: the cases of a parameterized test ran beside other
    // fixtures, whose deploys put the stopped run's keys back first.
    [Test]
    [NonParallelizable]
    public void KeysAStoppedRunRecordedNotValid_ComeBackValidated_SayingSo() => KeysAStoppedRunRecordedWeaker(notEnforced: false);

    [Test]
    [NonParallelizable]
    public void KeysAStoppedRunRecordedNotEnforced_ComeBackEnforced_SayingSo() => KeysAStoppedRunRecordedWeaker(notEnforced: true);

    private void KeysAStoppedRunRecordedWeaker(bool notEnforced)
    {
        NpgsqlConnection.ClearAllPools();
        using var r = Seeded();
        var v18 = Convert.ToInt32(r.Scalar("SELECT current_setting('server_version_num')::int")) >= 180000;
        if (notEnforced && !v18) Assert.Ignore("NOT ENFORCED arrived in PostgreSQL 18");
        var weak = notEnforced ? "NOT ENFORCED" : "NOT VALID";
        r.Exec($@"CREATE TABLE ""{r.Other}"".""W"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL); INSERT INTO ""{r.Other}"".""W"" VALUES (1, 1);
                  ALTER TABLE ""{r.Other}"".""W"" ADD CONSTRAINT fk_w FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"") {weak};
                  CREATE TABLE ""{r.Other}"".""T"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL CONSTRAINT fk_t REFERENCES ""{r.Schema}"".""Parent"" (""Id"")); INSERT INTO ""{r.Other}"".""T"" VALUES (1, 1);");
        Assert.That(r.Key("fk_w"), Is.EqualTo("1|0"), "setup: not validated");
        var killed = new Run(_connectionString, _mainDb);
        var pid = killed.Scalar("SELECT pg_backend_pid()");
        killed.DeployShortOfTheForeignKeyPass(r.Json("VARCHAR(60)"), _productName);
        Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("2"), "setup: both keys set aside");
        r.Exec($"SELECT pg_terminate_backend({pid})");
        killed.Abandon();
        r.Exec($@"DROP SCHEMA IF EXISTS ""{killed.Other}"" CASCADE; DROP SCHEMA IF EXISTS ""{killed.Schema}"" CASCADE;");

        using var other = new Run(_connectionString, _mainDb);
        var otherPid = other.Scalar("SELECT pg_backend_pid()");
        var log = Notices(other.Conn, () => RunTableQuenchProc(other.Conn.CreateCommand(), OtherProductsTable(other), productName: $"Unrelated_{r.Schema}"));
        var created = other.Scalar($@"SELECT string_agg(""ObjectName"" || '=' || COALESCE(""Detail"", ''), ',' ORDER BY ""ObjectName"") FROM ""SchemaSmith"".""ChangeAudit""
                                      WHERE ""SessionId"" = {otherPid} AND ""ObjectType"" = 'foreignKey' AND ""ActionType"" = 'created' AND ""ObjectName"" LIKE '{r.Other}.%'");
        var child = $"{r.Other}.\"W\"";
        var warning = $"WARNING: Foreign key {child}.fk_w was NOT VALID{(v18 ? " or NOT ENFORCED" : "")} when a run that stopped before putting it back set it aside; " +
                      "it is restored validated and enforced. To have it NOT VALID again: ";
        var at = log.IndexOf(warning, StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(at, Is.GreaterThanOrEqualTo(0), log);
            Assert.That(log, Does.Not.Contain($"Restoring foreign key {r.Other}.W.fk_w"), "the warning stands in for the restore line");
            Assert.That(log, Does.Contain($"Restoring foreign key {r.Other}.T.fk_t (recorded by an earlier run)"));
            Assert.That(log, Does.Not.Contain("WARNING: Foreign key " + r.Other + ".\"T\""), "a validated key comes back as it was");
            Assert.That(created, Is.EqualTo($"{r.Other}.T.fk_t=,{r.Other}.W.fk_w=restoredStrongerThanRecorded"));
            Assert.That(r.Key("fk_w"), Is.EqualTo("1|1"), "validated");
            Assert.That(r.Key("fk_t"), Is.EqualTo("1|1"));
            if (v18) Assert.That(r.Scalar("SELECT conenforced::text FROM pg_constraint WHERE conname = 'fk_w'"), Is.EqualTo("true"), "enforced");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
        });

        // The statements it names give the key the state it had.
        var rest = log[(at + warning.Length)..];
        var notValidAgain = rest[..(rest.IndexOf(" NOT VALID;", StringComparison.Ordinal) + " NOT VALID;".Length)];
        r.Exec(notValidAgain);
        Assert.That(r.Key("fk_w"), Is.EqualTo("1|0"), "NOT VALID again: " + notValidAgain);
        if (notEnforced)
        {
            var prefix = "To have it NOT ENFORCED: ";
            var tail = rest[(rest.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length)..];
            r.Exec(tail[..(tail.IndexOf(" NOT ENFORCED;", StringComparison.Ordinal) + " NOT ENFORCED;".Length)]);
            Assert.That(r.Scalar("SELECT conenforced::text FROM pg_constraint WHERE conname = 'fk_w'"), Is.EqualTo("false"), "NOT ENFORCED again");
        }
    }

    // The same, for a key the product that owns its table declares without Validated: its deploy adds the key validated, says
    // so, and names the declaration that gives it the state it had.
    [Test]
    [NonParallelizable]
    public void ADeclaredKeyAStoppedRunRecordedNotValid_ComesBackValidated_SayingSo()
    {
        NpgsqlConnection.ClearAllPools();
        using var r = Seeded();
        var v18 = Convert.ToInt32(r.Scalar("SELECT current_setting('server_version_num')::int")) >= 180000;
        using var other = new Run(_connectionString, _mainDb);
        var childJson = $$"""
[ { "Schema": "{{r.Other}}", "Name": "C",
    "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "ParentId", "DataType": "INT", "Nullable": true } ],
    "ForeignKeys": [ { "Name": "fk_c", "Columns": "ParentId", "RelatedTableSchema": "{{r.Schema}}", "RelatedTable": "Parent", "RelatedColumns": "Id" } ] } ]
""";
        RunTableQuenchProc(other.Conn.CreateCommand(), childJson, productName: $"Owner_{r.Schema}");
        r.Exec($@"INSERT INTO ""{r.Other}"".""C"" VALUES (1, 1); ALTER TABLE ""{r.Other}"".""C"" DROP CONSTRAINT fk_c;
                  ALTER TABLE ""{r.Other}"".""C"" ADD CONSTRAINT fk_c FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"") NOT VALID;");
        Assert.That(r.Key("fk_c"), Is.EqualTo("1|0"), "setup: not validated");
        var killed = new Run(_connectionString, _mainDb);
        var pid = killed.Scalar("SELECT pg_backend_pid()");
        killed.DeployShortOfTheForeignKeyPass(r.Json("VARCHAR(60)"), _productName);
        Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("1"), "setup: the key is set aside");
        r.Exec($"SELECT pg_terminate_backend({pid})");
        killed.Abandon();
        r.Exec($@"DROP SCHEMA IF EXISTS ""{killed.Other}"" CASCADE; DROP SCHEMA IF EXISTS ""{killed.Schema}"" CASCADE;");

        var otherPid = other.Scalar("SELECT pg_backend_pid()");
        var log = Notices(other.Conn, () => RunTableQuenchProc(other.Conn.CreateCommand(), childJson, productName: $"Owner_{r.Schema}"));
        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Contain($"WARNING: Foreign key {r.Other}.C.fk_c was NOT VALID{(v18 ? " or NOT ENFORCED" : "")} when a run that stopped before putting it back " +
                                          "set it aside; it is restored validated and enforced. To have it NOT VALID again, declare it with Validated false" +
                                          (v18 ? "; to have it NOT ENFORCED, with Enforced false." : ".")));
            Assert.That(other.Scalar($@"SELECT COALESCE(""Detail"", '') FROM ""SchemaSmith"".""ChangeAudit"" WHERE ""SessionId"" = {otherPid} AND ""ObjectType"" = 'foreignKey'
                                        AND ""ActionType"" = 'created' AND ""ObjectName"" = '{r.Other}.C.fk_c' ORDER BY ""Id"" DESC LIMIT 1"), Is.EqualTo("restoredStrongerThanRecorded"), "its newest row: the first deploy wrote one too");
            Assert.That(r.Key("fk_c"), Is.EqualTo("1|1"), "validated");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
        });
    }

    // A deploy putting back a stopped run's keys holds the lock exclusively while it does, so a rebuild that would record
    // more waits for it; past its lock timeout it is refused before anything changes, naming what it waited for.
    [Test]
    [NonParallelizable]
    public void ARebuildThatCannotTakeTheLockInItsTimeout_IsRefusedBeforeAnythingChanges_NamingWhatItWaitedFor()
    {
        NpgsqlConnection.ClearAllPools();
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""Y"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL CONSTRAINT fk_y REFERENCES ""{r.Schema}"".""Parent"" (""Id""));");
        var before = Oid(r);
        using var holder = new Run(_connectionString, _mainDb);
        holder.Exec("SELECT pg_advisory_lock(hashtext('SchemaSmith:RebuildSetAside'), 0)");

        r.Exec("SET lock_timeout = '1s'");
        var ex = Assert.Catch(() => Deploy(r, r.Json("VARCHAR(60)")));
        r.Exec("RESET lock_timeout");
        holder.Exec("SELECT pg_advisory_unlock(hashtext('SchemaSmith:RebuildSetAside'), 0)");

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain("stopped before anything changed")
                .And.Contain("another deploy in this database that was putting back foreign keys a table rebuild had set aside"));
            Assert.That(Oid(r), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(r.Key("fk_y"), Is.EqualTo("1|1"), "and its key is where it was");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
        });
    }


    // A deploy putting back a stopped run's keys holds the lock exclusively and adds a key to a table another deploy's
    // table pass already holds, while that deploy's rebuild waits for the lock: each waits for the other, and the engine
    // stops one. Whichever it is, it is stopped with the engine's deadlock code, which SchemaQuench runs again, and the
    // other goes on.
    private static string Holding(Run r, string table) => r.Scalar($@"
        SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}' AND ""ChildTable"" = '{table}'");

    // A waiting session checks for a deadlock once, when its deadlock_timeout runs out, and the session whose check finds it
    // is the one stopped. In each test the session to be stopped waits last, once the other is seen waiting for it: the
    // cycle is there before its check, however slow the server is. The other's check is put off past the end of the test.
    private static void DeadlockTimeout(Run r, string value) => r.Exec($"SET deadlock_timeout = '{value}'");

    private static void WaitUntilBlockedBy(Run holder, Run waiter, System.Threading.Tasks.Task statement)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (holder.Scalar($"SELECT {holder.Pid} = ANY(pg_blocking_pids({waiter.Pid}))") != "True")
        {
            if (statement.IsCompleted) Assert.Fail("setup: the statement was to wait for the other session, and ended");
            if (waited.Elapsed > TimeSpan.FromSeconds(60)) Assert.Fail("setup: the statement does not wait for the other session");
            System.Threading.Thread.Sleep(50);
        }
    }

    [Test]
    [NonParallelizable]
    public void ARestoreStoppedForADeadlockWithARebuild_LetsTheRebuildGoOn_AndIsRunAgain()
    {
        NpgsqlConnection.ClearAllPools();
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""Y"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL CONSTRAINT fk_y REFERENCES ""{r.Schema}"".""Parent"" (""Id""));
                  CREATE TABLE ""{r.Other}"".""Z"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL);
                  INSERT INTO ""SchemaSmith"".""RebuildSetAsideForeignKeys"" (""ChildSchema"", ""ChildTable"", ""KeyName"", ""ParentSchema"", ""ParentTable"", ""ChildColumnNames"", ""ReferencedColumnNames"",
                     ""DeleteAction"", ""UpdateAction"", ""MatchType"", ""IsDeferrable"", ""InitiallyDeferred"", ""WasTrusted"", ""Declared"")
                  VALUES ('{r.Other}', 'Z', 'fk_z', '{r.Schema}', 'Parent', '[""ParentId""]', '[""Id""]', 'NO ACTION', 'NO ACTION', 'SIMPLE', FALSE, FALSE, TRUE, FALSE);");
        using var restorer = new Run(_connectionString, _mainDb);
        DeadlockTimeout(restorer, "1s"); // the restore is the one stopped
        DeadlockTimeout(r, "10min");
        // Held already, as it is once the restore has decided whose the records are, so that the rebuild can wait first.
        restorer.Exec("SELECT pg_advisory_lock(hashtext('SchemaSmith:RebuildSetAside'), 0)");
        // The rebuilding deploy's table pass has already changed table Z, and holds it.
        r.Exec("BEGIN");
        r.Exec($@"LOCK TABLE ""{r.Other}"".""Z"" IN ACCESS EXCLUSIVE MODE");
        var json = r.Json("VARCHAR(60)");
        var rebuild = System.Threading.Tasks.Task.Run(() => r.ForeignKeyPassAfterRebuild(json, _productName));
        WaitUntilBlockedBy(restorer, r, rebuild);

        var stopped = Assert.Catch<PostgresException>(() => restorer.ForeignKeyPass(OtherProductsTable(restorer), whatIf: false));
        Assert.DoesNotThrow(() => Assert.That(rebuild.Wait(TimeSpan.FromSeconds(60)), Is.True), "the rebuild goes on");
        r.Exec("COMMIT");

        Assert.Multiple(() =>
        {
            Assert.That(stopped?.SqlState, Is.EqualTo(PostgresErrorCodes.DeadlockDetected), "the restore is stopped with the code SchemaQuench runs again on");
            Assert.That(restorer.LockModes(), Is.EqualTo("none"), "having let the lock go");
            Assert.That(Holding(r, "Z"), Is.EqualTo("0"), "the deploy that went on put back the key the restore was stopped on");
            Assert.That(r.Key("fk_z"), Is.EqualTo("1|1"));
            Assert.That(r.Key("fk_y"), Is.EqualTo("1|1"), "the rebuild put its own key back");
        });
    }

    [Test]
    [NonParallelizable]
    public void ARebuildStoppedForADeadlockWithARestore_SaysToRunAgain_WithTheCodeSchemaQuenchRunsAgainOn()
    {
        NpgsqlConnection.ClearAllPools();
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""Y"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL CONSTRAINT fk_y REFERENCES ""{r.Schema}"".""Parent"" (""Id""));
                  CREATE TABLE ""{r.Other}"".""Z"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL);");
        var before = Oid(r);
        using var restorer = new Run(_connectionString, _mainDb);
        DeadlockTimeout(r, "1s"); // the rebuild is the one stopped
        DeadlockTimeout(restorer, "10min");
        // The restore holds the lock exclusively; the rebuilding deploy's table pass holds table Z and waits for the lock.
        restorer.Exec("SELECT pg_try_advisory_lock(hashtext('SchemaSmith:RebuildSetAside'), 0)");
        r.Exec("BEGIN");
        r.Exec($@"LOCK TABLE ""{r.Other}"".""Z"" IN ACCESS EXCLUSIVE MODE");
        var restore = System.Threading.Tasks.Task.Run(() =>
        {
            try { restorer.Exec($@"ALTER TABLE ""{r.Other}"".""Z"" ADD CONSTRAINT fk_z FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"")"); }
            // Stopped in the rebuild's place, it lets the lock go as the product does: the test then fails at once.
            catch (PostgresException) { restorer.Exec("SELECT pg_advisory_unlock(hashtext('SchemaSmith:RebuildSetAside'), 0)"); throw; }
        });
        WaitUntilBlockedBy(r, restorer, restore);

        var stopped = Assert.Catch<PostgresException>(() => r.ForeignKeyPassAfterRebuild(r.Json("VARCHAR(60)"), _productName));
        r.Exec("ROLLBACK");
        Assert.DoesNotThrow(() => Assert.That(restore.Wait(TimeSpan.FromSeconds(60)), Is.True), "the restore goes on");
        restorer.Exec("SELECT pg_advisory_unlock(hashtext('SchemaSmith:RebuildSetAside'), 0)");

        Assert.Multiple(() =>
        {
            Assert.That(stopped?.SqlState, Is.EqualTo(PostgresErrorCodes.DeadlockDetected), "stopped with the code SchemaQuench runs again on");
            Assert.That(stopped?.MessageText, Does.Contain($"Rebuild of {r.Schema}.Parent stopped before anything changed")
                .And.Contain("needed a table this deploy had already changed").And.EndWith("Run again."));
            Assert.That(Oid(r), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(r.Key("fk_y"), Is.EqualTo("1|1"), "and its key is where it was");
        });
    }

    // ---- rows the deploy did not write ----------------------------------------------------------------------------------
    // A role with data rights on the SchemaSmith schema can write "SchemaSmith"."RebuildSetAsideForeignKeys", and the next
    // deploy runs as whoever deploys. A row this run did not write is rebuilt only from checked parts; one that does not
    // check out is named and left in place, and nothing in it is run.

    private static string Lit(string value) => "'" + value.Replace("'", "''") + "'";

    private static void Plant(Run r, string key, string parentTable, string childColumns, string referencedColumns, string deleteAction,
                              string deleteSetColumns = null, bool? isPeriod = null)
        => r.Exec(@"INSERT INTO ""SchemaSmith"".""RebuildSetAsideForeignKeys"" (""ChildSchema"", ""ChildTable"", ""KeyName"", ""ParentSchema"", ""ParentTable"",
                      ""ChildColumnNames"", ""ReferencedColumnNames"", ""DeleteAction"", ""UpdateAction"", ""DeleteSetColumnNames"", ""IsPeriod"", ""MatchType"", ""IsDeferrable"", ""InitiallyDeferred"", ""WasTrusted"", ""Declared"")
                    VALUES (" + $"{Lit(r.Other)}, 'C', {Lit(key)}, {Lit(r.Schema)}, {Lit(parentTable)}, {Lit(childColumns)}, {Lit(referencedColumns)}, {Lit(deleteAction)}, "
                  + $"'NO ACTION', {(deleteSetColumns == null ? "NULL" : Lit(deleteSetColumns))}, {(isPeriod == null ? "NULL" : isPeriod.Value ? "TRUE" : "FALSE")}, 'SIMPLE', FALSE, FALSE, TRUE, FALSE)");

    // The columns a delete action sets come from the record too, so a planted list naming a column outside the key is
    // refused by name, not run.
    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatSetsAColumnOutsideTheKey_IsNamed_AndChangesNothing()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL, ""Secret"" INT NULL);");
        Plant(r, "fk_setcols", "Parent", "[\"ParentId\"]", "[\"Id\"]", "SET NULL", deleteSetColumns: "[\"Secret\"]");

        var log = DeployCollectingNotices(r, Unrelated(r));

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar("SELECT COUNT(*) FROM pg_constraint WHERE contype = 'f' AND conname = 'fk_setcols'"), Is.EqualTo("0"), "a key was added from the planted row");
            Assert.That(log, Does.Contain("WARNING: Not restoring foreign key").And.Contain("fk_setcols").And.Contain("the columns its delete action sets are not some of its own columns"),
                "the row is named, with why it is not restored");
        });
    }

    // A PERIOD key (PostgreSQL 18) recorded by a stopped run was put back without PERIOD, which the server refuses for a
    // key into a primary key WITHOUT OVERLAPS. It is put back with PERIOD.
    [Test]
    [NonParallelizable]
    public void APeriodKeyAStoppedRunRecorded_IsRestoredWithPeriod()
    {
        using var r = Seeded();
        if (Convert.ToInt32(r.Scalar("SELECT current_setting('server_version_num')")) < 180000)
            Assert.Ignore("A PERIOD foreign key arrived in PostgreSQL 18.");
        try { r.Exec("CREATE EXTENSION IF NOT EXISTS btree_gist"); }
        catch (PostgresException e) { Assert.Ignore($"btree_gist, which a WITHOUT OVERLAPS key on an integer needs, is not available: {e.Message}"); }
        r.Exec($@"CREATE TABLE ""{r.Schema}"".""PP"" (""Id"" INT NOT NULL, ""ValidAt"" DATERANGE NOT NULL, PRIMARY KEY (""Id"", ""ValidAt"" WITHOUT OVERLAPS));
                  CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ValidAt"" DATERANGE NULL);");
        Plant(r, "fk_period", "PP", "[\"Id\", \"ValidAt\"]", "[\"Id\", \"ValidAt\"]", "NO ACTION", isPeriod: true);

        var log = DeployCollectingNotices(r, Unrelated(r));

        Assert.That(r.Scalar("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'fk_period'") ?? "(the key was not restored)", Does.Contain("PERIOD \"ValidAt\""), log);
    }

    // F5 follow-up: a record whose column list for the delete action is not a JSON list of names is that record's problem,
    // named as the other column lists are, not an error that ends the pass.
    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_WhoseDeleteSetColumnsAreNotAList_IsNamed_AndChangesNothing()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL);");
        Plant(r, "fk_setnotjson", "Parent", "[\"ParentId\"]", "[\"Id\"]", "SET NULL", deleteSetColumns: "ParentId");
        Plant(r, "fk_setscalar", "Parent", "[\"ParentId\"]", "[\"Id\"]", "SET NULL", deleteSetColumns: "\"ParentId\"");

        var log = DeployCollectingNotices(r, Unrelated(r));

        Assert.Multiple(() =>
        {
            foreach (var key in new[] { "fk_setnotjson", "fk_setscalar" })
            {
                Assert.That(r.Scalar($"SELECT COUNT(*) FROM pg_constraint WHERE contype = 'f' AND conname = '{key}'"), Is.EqualTo("0"), $"{key}: a key was added from the planted row");
                Assert.That(log, Does.Contain($"Not restoring foreign key {r.Other}.\"C\".{key} recorded"), $"{key}: the row is not named");
            }
            Assert.That(log, Does.Contain("its column lists are not lists of column names"), "the reason is not the one the other column lists give");
        });
    }

    // F5 follow-up: a database whose table of set-aside keys predates the two columns gains them on the next kindle, and a
    // record written before (both NULL) is restored as the plain key it was, without a warning.
    [Test]
    [NonParallelizable]
    public void ASetAsideTableFromBeforeTheTwoColumns_GainsThem_AndAnOlderRecordIsRestoredAsItWas()
    {
        using var r = Seeded();
        using var kindle = r.Conn.CreateCommand();
        try
        {
            r.Exec(@"ALTER TABLE ""SchemaSmith"".""RebuildSetAsideForeignKeys"" DROP COLUMN ""DeleteSetColumnNames"", DROP COLUMN ""IsPeriod""");
            ForgeKindler.KindleOneFile(kindle, "Kindling_RebuildSetAsideForeignKeys_Table.sql", Platform.PostgreSQL, replaceTableDefToken: true);
            Assert.That(r.Scalar(@"SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'SchemaSmith' AND table_name = 'RebuildSetAsideForeignKeys'
                                    AND column_name IN ('DeleteSetColumnNames', 'IsPeriod')"), Is.EqualTo("2"), "the kindle did not add the two columns");

            r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL);");
            Plant(r, "fk_older", "Parent", "[\"ParentId\"]", "[\"Id\"]", "SET NULL");
            var log = DeployCollectingNotices(r, Unrelated(r));

            Assert.Multiple(() =>
            {
                Assert.That(r.Scalar("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'fk_older'"),
                    Is.EqualTo($@"FOREIGN KEY (""ParentId"") REFERENCES {r.Schema}.""Parent""(""Id"") ON DELETE SET NULL"), log);
                Assert.That(log, Does.Not.Contain("WARNING"), "an older record restored with a warning");
            });
        }
        finally
        {
            // Put the table back in its current shape whatever happened, for the tests that follow.
            ForgeKindler.KindleOneFile(kindle, "Kindling_RebuildSetAsideForeignKeys_Table.sql", Platform.PostgreSQL, replaceTableDefToken: true);
        }
    }

    private string DeployCollectingNotices(Run r, string json)
    {
        var lines = new System.Collections.Generic.List<string>();
        void Collect(object _, NpgsqlNoticeEventArgs e) { lock (lines) lines.Add(e.Notice.MessageText); }
        var conn = (NpgsqlConnection)r.Conn;
        conn.Notice += Collect;
        try { Deploy(r, json); }
        finally { conn.Notice -= Collect; }
        return string.Join(" | ", lines);
    }

    private static string Unrelated(Run r) => $$"""
[ { "Schema": "{{r.Other}}", "Name": "Unrelated", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]
""";

    // Plain tests over one body rather than test cases: [NonParallelizable] on a parameterized method did not keep its cases
    // out of the parallel group, and another fixture's deploy into the same database could act on the records first.
    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Action() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("action", "[\"ParentId\"]", "[\"Id\"]", "CASCADE, DROP COLUMN \"Secret\"", "are not ones a foreign key can have");

    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Second() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("second", "[\"ParentId\"]", "[\"Id\"]", "NO ACTION; DROP TABLE {canary}", "are not ones a foreign key can have");

    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Columns() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("columns", "[\"ParentId\\\") REFERENCES {parent} (\\\"Id\\\"), DROP COLUMN \\\"Secret\"]", "[\"Id\"]", "NO ACTION", "are not columns of");

    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Refcols() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("refcols", "[\"ParentId\"]", "[\"Id\\\"), DROP COLUMN \\\"Secret\"]", "NO ACTION", "referenced columns are not columns of");

    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Text() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("text", "FOREIGN KEY (\"ParentId\") REFERENCES {parent} (\"Id\"), DROP COLUMN \"Secret\"", "[\"Id\"]", "NO ACTION", "are not lists of column names");

    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Parent() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("parent", "[\"ParentId\"]", "[\"Id\"]", "NO ACTION", "is not a table in this database");

    private void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing(string shape, string childColumns, string referencedColumns,
                                                                                    string deleteAction, string expected)
    {
        using var r = Seeded();
        var key = $"fk_{shape}";
        var canary = $@"""{r.Other}"".""Canary""";
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL, ""Secret"" INT NULL); CREATE TABLE {canary} (""Id"" INT NULL);");
        string Fill(string v) => v.Replace("{canary}", canary).Replace("{parent}", $@"\""{r.Schema}\"".\""Parent\""");
        Plant(r, key, shape == "parent" ? "None" : "Parent", Fill(childColumns), Fill(referencedColumns), Fill(deleteAction));

        var log = DeployCollectingNotices(r, Unrelated(r));

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = '{r.Other}' AND table_name = 'C' AND column_name = 'Secret'"),
                Is.EqualTo("1"), "the planted clause ran: the column is gone");
            Assert.That(r.Scalar($"SELECT to_regclass('{canary.Replace("'", "''")}') IS NOT NULL"), Is.EqualTo("True"), "the planted statement ran: the table is gone");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM pg_constraint WHERE contype = 'f' AND conname = '{key}'"), Is.EqualTo("0"), "a key was added from the planted row");
            Assert.That(log, Does.Contain("WARNING: Not restoring foreign key").And.Contain(key).And.Contain(expected), "the row is named, with why it is not restored");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""KeyName"" = '{key}' AND ""ChildSchema"" = '{r.Other}'"),
                Is.EqualTo("1"), "the row is left for a person to review");
        });
    }

    // A row this run did not write does not make a declared key that is missing come back unvalidated.
    [Test]
    [NonParallelizable]
    public void APlantedRow_CannotMakeADeclaredKeyComeBackNotValid()
    {
        using var r = Seeded();
        Deploy(r, r.Json("VARCHAR(50)", child: true, childKey: "fk_decl"));
        r.Exec($@"ALTER TABLE ""{r.Schema}"".""Child"" DROP CONSTRAINT fk_decl;
                  INSERT INTO ""SchemaSmith"".""RebuildSetAsideForeignKeys"" (""ChildSchema"", ""ChildTable"", ""KeyName"", ""ParentSchema"", ""ParentTable"", ""ChildColumnNames"",
                      ""ReferencedColumnNames"", ""DeleteAction"", ""UpdateAction"", ""MatchType"", ""IsDeferrable"", ""InitiallyDeferred"", ""WasTrusted"", ""Declared"")
                  VALUES ('{r.Schema}', 'Child', 'fk_decl', '{r.Schema}', 'Parent', '[""ParentId""]', '[""Id""]', 'NO ACTION', 'NO ACTION', 'SIMPLE', FALSE, FALSE, FALSE, TRUE);");

        Deploy(r, r.Json("VARCHAR(50)", child: true, childKey: "fk_decl"));

        Assert.That(r.Key("fk_decl"), Is.EqualTo("1|1"), "the declared key is back validated, whatever the planted row said");
    }

    // A key a stopped run set aside as NOT VALID, over a row that violates it: the next deploy adds the key
    // validated, which the violating row stops. The deploy stops naming the key, with the statement that adds
    // it NOT VALID, and changes nothing else.
    [Test]
    [NonParallelizable]
    public void ANotValidKeyLeftByAStoppedRun_OverAViolatingRow_StopsTheDeployNamingIt_AndChangesNothingElse()
    {
        using var r = Seeded();
        Deploy(r, r.Json("VARCHAR(50)", child: true, childKey: "fk_notvalid"));
        r.Exec($@"ALTER TABLE ""{r.Schema}"".""Child"" DROP CONSTRAINT fk_notvalid;
                  INSERT INTO ""{r.Schema}"".""Child"" (""Id"", ""ParentId"") VALUES (10, 99);
                  ALTER TABLE ""{r.Schema}"".""Child"" ADD CONSTRAINT fk_notvalid FOREIGN KEY (""ParentId"") REFERENCES ""{r.Schema}"".""Parent"" (""Id"") NOT VALID;");
        Assert.That(r.Key("fk_notvalid"), Is.EqualTo("1|0"), "setup: the key is NOT VALID over a row that violates it");
        using (var stopped = new Run(_connectionString, _mainDb))
        {
            var parse = ForgeKindler.GetParseTableJsonScript(Platform.PostgreSQL);
            stopped.Exec("DO $t$\nDECLARE\n  table_json TEXT = '" + r.Json("VARCHAR(60)", child: true, childKey: "fk_notvalid").Replace("'", "''") + "';\n  sql_script TEXT = '';\n  p_UpdateFillFactor BOOLEAN = FALSE;\nBEGIN\n" + parse + "\nEND $t$;");
            stopped.Exec($@"CALL ""SchemaSmith"".""RebuildTable""('{r.Schema}', 'Parent', FALSE);");
        }
        try
        {
            var ex = Assert.Catch(() => Deploy(r, r.Json("VARCHAR(60)", child: true, childKey: "fk_notvalid")));

            Assert.Multiple(() =>
            {
                Assert.That(ex!.Message, Does.Contain("fk_notvalid").And.Contain("was NOT VALID when a run that stopped before putting it back set it aside").And.Contain("before any deploy to this database can continue").And.Contain("NOT VALID; then delete its row"));
                Assert.That(r.Scalar("SELECT COUNT(*) FROM pg_constraint WHERE contype = 'f' AND conname = 'fk_notvalid'"), Is.EqualTo("0"), "the key was added anyway");
                Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""{r.Schema}"".""Child"" WHERE ""Id"" = 10"), Is.EqualTo("1"), "the violating row is untouched");
                Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Schema}' AND ""KeyName"" = 'fk_notvalid'"),
                    Is.EqualTo("1"), "the row stays for a person");
            });
        }
        finally
        {
            r.Exec($@"DELETE FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Schema}'");
        }
    }

    // This run's own keys come back as the catalog defined them, not as the table says by the time the pass reads it.
    [Test]
    public void AKeyThisRunSetAside_IsRestoredFromItsOwnCopy_WhateverItsRowSaysByThen()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE ""{r.Other}"".""C"" (""Id"" INT NOT NULL, ""ParentId"" INT NULL CONSTRAINT fk_own REFERENCES ""{r.Schema}"".""Parent"" (""Id"") ON DELETE CASCADE);");
        var parse = ForgeKindler.GetParseTableJsonScript(Platform.PostgreSQL);
        r.Exec("DO $t$\nDECLARE\n  table_json TEXT = '" + r.Json("VARCHAR(60)").Replace("'", "''") + "';\n  sql_script TEXT = '';\n  p_UpdateFillFactor BOOLEAN = FALSE;\nBEGIN\n" + parse + "\nEND $t$;");
        r.Exec($@"CALL ""SchemaSmith"".""RebuildTable""('{r.Schema}', 'Parent', FALSE);");
        using (var writer = new Run(_connectionString, _mainDb))
            writer.Exec($@"UPDATE ""SchemaSmith"".""RebuildSetAsideForeignKeys"" SET ""ChildColumnNames"" = '[""Nope""]' WHERE ""ChildSchema"" = '{r.Other}' AND ""KeyName"" = 'fk_own'");

        Deploy(r, r.Json("VARCHAR(60)"));

        Assert.Multiple(() =>
        {
            Assert.That(r.Key("fk_own"), Is.EqualTo("1|1"), "the key this run set aside is back");
            Assert.That(r.Scalar("SELECT confdeltype::text FROM pg_constraint WHERE conname = 'fk_own'"), Is.EqualTo("c"), "as it was captured");
            Assert.That(r.Scalar($@"SELECT COUNT(*) FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""ChildSchema"" = '{r.Other}'"), Is.EqualTo("0"));
        });
    }

    // A deploy reads the set-aside records once; another deploy can clear one after that -- restored and then dropped as a
    // key its product removed. The first one then added the key again from its own copy and undid the removal. The other
    // session clears the record and holds the table, so this deploy has read the record and waits to act on it.
    [Test]
    [NonParallelizable]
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
                      INSERT INTO ""SchemaSmith"".""RebuildSetAsideForeignKeys"" (""ChildSchema"", ""ChildTable"", ""KeyName"", ""ParentSchema"", ""ParentTable"", ""ChildColumnNames"", ""ReferencedColumnNames"",
                                                                       ""DeleteAction"", ""UpdateAction"", ""MatchType"", ""IsDeferrable"", ""InitiallyDeferred"", ""WasTrusted"", ""Declared"")
                      VALUES ('{r.Other}', 'C', 'fk_cleared', '{r.Schema}', 'Parent', '[""ParentId""]', '[""Id""]', 'NO ACTION', 'NO ACTION', 'SIMPLE', FALSE, FALSE, TRUE, FALSE);");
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
