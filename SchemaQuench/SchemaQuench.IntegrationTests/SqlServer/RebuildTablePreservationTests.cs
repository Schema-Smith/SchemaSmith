// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

// A table rebuild drops every foreign key that references the table, because sp_rename carries an inbound key onto the
// table moved aside. Only keys this package declares came back, so a key held by another product's table, or one a DBA
// added, was gone for good; and a declared key that was untrusted or disabled came back trusted and enabled -- or failed
// on the orphan rows it had been created over, after the rebuild had committed. A rebuild now sets every inbound key
// aside and the foreign-key pass restores it in the state it was captured in.
[Category("SqlServer")]
[Parallelizable(scope: ParallelScope.Self)]
public class RebuildTablePreservationTests : BaseTableQuenchTests
{
    private sealed class Run : IDisposable
    {
        public readonly SqlConnection Conn;
        public readonly string Token = $"Rbk{Guid.NewGuid().ToString("N")[..8]}";
        public string Parent => $"{Token}_P";

        public Run(string connectionString, string db)
        {
            Conn = (SqlConnection)DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(connectionString);
            Conn.Open();
            Conn.ChangeDatabase(db);
        }

        /// <summary>For a test that needs the first lock timeout itself, not what the retry makes of it.</summary>
        public bool SingleAttempt { get; set; }

        public void Exec(string sql)
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandTimeout = 300;
            cmd.CommandText = sql;
            if (SingleAttempt) cmd.ExecuteNonQuery();
            else TransientRetry.Run(() => cmd.ExecuteNonQuery());
        }

        public string Scalar(string sql)
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandTimeout = 300;
            cmd.CommandText = sql;
            var v = cmd.ExecuteScalar();
            return v == null || v == DBNull.Value ? null : v.ToString();
        }

        public void Parse(string json)
        {
            var (createTables, fillTables) = ForgeKindler.GetParseTableJsonPhases(Platform.SqlServer);
            using var cmd = Conn.CreateCommand();
            cmd.CommandTimeout = 300;
            cmd.CommandText = createTables;
            cmd.ExecuteNonQuery();
            cmd.CommandText = "DECLARE @v_SQL NVARCHAR(MAX) = ''\nSET NOCOUNT ON\n" + fillTables;
            cmd.Parameters.Add("@TableDefinitions", SqlDbType.NVarChar, -1).Value = json;
            cmd.Parameters.Add("@UpdateFillFactor", SqlDbType.Bit).Value = false;
            cmd.ExecuteNonQuery();
        }

        // The deploy's table and foreign-key passes in one session, as SchemaQuench runs them.
        public void Deploy(string json, string product, bool foreignKeys = true, bool dropRemovedTables = false, bool dropUnknownIndexes = false, string settings = "")
        {
            Parse(json);
            Exec("EXEC SchemaSmith.MissingTableAndColumnQuench @WhatIf = 0");
            Exec($"EXEC SchemaSmith.ModifiedTableQuench @ProductName = '{product}', @WhatIf = 0, @DropUnknownIndexes = {(dropUnknownIndexes ? 1 : 0)}, @DropTablesRemovedFromProduct = {(dropRemovedTables ? 1 : 0)}, @RebuildPolicyMode = 'ALWAYS'{settings}");
            Exec($"EXEC SchemaSmith.MissingIndexesAndConstraintsQuench '{product}', 0");
            if (foreignKeys) Exec($"EXEC SchemaSmith.ForeignKeyQuench @ProductName = '{product}', @WhatIf = 0");
        }

        public string ParentJson(string valType, string childTable = null, string childKey = null, string idType = "INT")
        {
            var parent = $$"""
  { "Schema": "[dbo]", "Name": "[{{Parent}}]",
    "Columns": [ { "Name": "[Id]", "DataType": "{{idType}}", "Nullable": false }, { "Name": "[Val]", "DataType": "{{valType}}", "Nullable": true } ],
    "Indexes": [ { "Name": "[PK_{{Parent}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
""";
            var child = childTable == null ? "" : $$"""
,
  { "Schema": "[dbo]", "Name": "[{{childTable}}]",
    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[ParentId]", "DataType": "{{idType}}", "Nullable": true } ],
    "ForeignKeys": [ { "Name": "[{{childKey}}]", "Columns": "[ParentId]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Parent}}]", "RelatedColumns": "[Id]" } ] }
""";
            return "[" + parent + child + "]";
        }

        public string Key(string name, string column) => Scalar(
            $"SELECT CAST(CASE WHEN fk.referenced_object_id = OBJECT_ID('dbo.{Parent}') THEN 1 ELSE 0 END AS VARCHAR(1)) + '|' + " +
            $"CAST(fk.is_not_trusted AS VARCHAR(1)) + '|' + CAST(fk.is_disabled AS VARCHAR(1)) FROM sys.foreign_keys fk WHERE fk.[name] = '{name}'");

        public void Dispose()
        {
            Exec($@"
DECLARE @s NVARCHAR(MAX) = N'';
SELECT @s = @s + N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(parent_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME([name]) + N';'
  FROM sys.foreign_keys WHERE [name] LIKE '{Token}%';
EXEC (@s);
DECLARE @t NVARCHAR(MAX) = N'';
SELECT @t = @t + N'DROP TABLE ' + QUOTENAME(SCHEMA_NAME([schema_id])) + N'.' + QUOTENAME([name]) + N';' FROM sys.tables WHERE [name] LIKE '{Token}%';
EXEC (@t);
IF OBJECT_ID('SchemaSmith.RebuildSetAsideForeignKeys') IS NOT NULL DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{Token}%';
{RebuildSetAsideLock.ReleaseSql(Platform.SqlServer)}");
            Conn.Dispose();
        }

        public void End(string spid)
        {
            using var command = Conn.CreateCommand();
            ServerSession.End(command, Platform.SqlServer, long.Parse(spid));
        }

        // A session ended under the deploy, as a killed deploy's is: whatever it held goes with it, and the pool forgets it.
        public void Abandon()
        {
            SqlConnection.ClearPool(Conn);
            try { Conn.Dispose(); } catch (SqlException) { /* already ended */ }
        }

        public string LockMode() => Scalar("SELECT APPLOCK_MODE('public', N'SchemaSmith_RebuildSetAside', 'Session')");
    }

    private Run Seeded()
    {
        var r = new Run(_connectionString, _mainDb);
        r.Deploy(r.ParentJson("NVARCHAR(50)"), _productName);
        r.Exec($"INSERT INTO dbo.[{r.Parent}] (Id, Val) VALUES (1, 'a'), (2, 'b')");
        return r;
    }

    // A deploy that declares a key a rebuild set aside found it missing and added it in its batch; another deploy's restore
    // put it back between the look and the ADD, and the batch failed on the name. The other session holds the child table
    // with a data lock, which the catalog read does not wait on and the ADD does, then adds the key itself and commits.
    [Test]
    [NonParallelizable]
    public void ADeclaredKeyAnotherDeployRestoresFirst_DoesNotFailTheDeployThatDeclaresIt()
    {
        using var r = Seeded();
        var child = $"{r.Token}_C";
        var key = $"{r.Token}_fk_decl";
        r.Exec($"CREATE TABLE dbo.[{child}] (Id INT NOT NULL, ParentId INT NULL)");
        r.Parse($$"""
[ { "Schema": "[dbo]", "Name": "[{{child}}]",
    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[ParentId]", "DataType": "INT", "Nullable": true } ],
    "ForeignKeys": [ { "Name": "[{{key}}]", "Columns": "[ParentId]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{r.Parent}}]", "RelatedColumns": "[Id]" } ] } ]
""");
        var deploySpid = r.Scalar("SELECT @@SPID");

        using var other = (SqlConnection)DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        other.Open();
        other.ChangeDatabase(_mainDb);
        using var otherCmd = other.CreateCommand();
        otherCmd.CommandText = $"BEGIN TRAN; SELECT TOP (0) * FROM dbo.[{child}] WITH (TABLOCKX, HOLDLOCK);";
        otherCmd.ExecuteNonQuery();
        // Recorded only now: every deploy restores every set-aside key, so a row visible before the lock let another test's
        // deploy put the key back first and left this one nothing to wait on.
        r.Exec($@"INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames], [ReferencedColumnNames], [DeleteAction], [UpdateAction], [WasTrusted], [WasEnabled], [Declared])
                  VALUES ('dbo', '{child}', '{key}', 'dbo', '{r.Parent}', '<c i=""1"">ParentId</c>', '<c i=""1"">Id</c>', 'NO ACTION', 'NO ACTION', 1, 1, 1)");

        var deploy = Task.Run(() => r.Exec($"EXEC SchemaSmith.ForeignKeyQuench @ProductName = 'Declares_{r.Token}', @WhatIf = 0"));
        // Add the key only once the deploy's own ADD is waiting for the table: it has already looked, and found no key.
        otherCmd.CommandText = $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {deploySpid} AND wait_type LIKE 'LCK_M_SCH_M%'";
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (Convert.ToInt32(otherCmd.ExecuteScalar()) == 0 && !deploy.IsCompleted && waiting.Elapsed < TimeSpan.FromSeconds(60))
            Thread.Sleep(100);
        Assert.That(deploy.IsCompleted, Is.False, "setup: the deploy should be waiting at its ADD" + (deploy.Exception == null ? "" : ": " + deploy.Exception.GetBaseException().Message));
        otherCmd.CommandText = $"ALTER TABLE dbo.[{child}] ADD CONSTRAINT [{key}] FOREIGN KEY ([ParentId]) REFERENCES dbo.[{r.Parent}] ([Id]); COMMIT;";
        otherCmd.ExecuteNonQuery();

        // The deploy holds r.Conn until it finishes, so nothing reads through it before the wait.
        Exception failure = null;
        try { deploy.Wait(TimeSpan.FromMinutes(2)); }
        catch (AggregateException ex) { failure = ex; }
        Assert.That(failure, Is.Null, () => "the declared key is there, so there is nothing for this deploy to fail on: " + failure?.GetBaseException().Message);
        Assert.Multiple(() =>
        {
            Assert.That(r.Key(key, "ParentId"), Is.EqualTo("1|0|0"), "the key is on its table, trusted and enabled");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}'"), Is.EqualTo("0"), "a key back on its table is done with");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ObjectName LIKE '%{key}%' AND ActionType = 'created'"),
                Is.EqualTo("0"), "this deploy did not create the key, so it does not report creating it");
        });
    }

    // A deploy reads the set-aside records once; another deploy can clear one after that -- restored and then dropped as a
    // key its product removed. The first one then added the key again from its own copy and undid the removal. The other
    // session alters the child table, so this deploy has read the record and waits on the table to act on it.
    [Test]
    [NonParallelizable]
    public void ARecordClearedWhileAnotherDeployWaitsToActOnIt_IsNotRestoredByThatDeploy()
    {
        using var r = Seeded();
        var child = $"{r.Token}_C";
        var key = $"{r.Token}_fk_cleared";
        r.Exec($"CREATE TABLE dbo.[{child}] (Id INT NOT NULL, ParentId INT NULL)");
        r.Parse(r.ParentJson("NVARCHAR(50)"));
        var deploySpid = r.Scalar("SELECT @@SPID");

        using var other = (SqlConnection)DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        other.Open();
        other.ChangeDatabase(_mainDb);
        using var otherCmd = other.CreateCommand();
        otherCmd.CommandText = $"BEGIN TRAN; ALTER TABLE dbo.[{child}] ADD [Held] INT NULL;";
        otherCmd.ExecuteNonQuery();
        // Recorded only once the child is held: other fixtures deploy into this database alongside this one, and any
        // deploy restores any record, so a record written first could be restored by one of them before this test began.
        r.Exec($@"INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames], [ReferencedColumnNames], [DeleteAction], [UpdateAction], [WasTrusted], [WasEnabled], [Declared])
                  VALUES ('dbo', '{child}', '{key}', 'dbo', '{r.Parent}', '<c i=""1"">ParentId</c>', '<c i=""1"">Id</c>', 'NO ACTION', 'NO ACTION', 1, 1, 0)");

        var deploy = Task.Run(() => r.Exec($"EXEC SchemaSmith.ForeignKeyQuench @ProductName = 'Unrelated_{r.Token}', @WhatIf = 0"));
        otherCmd.CommandText = $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {deploySpid} AND wait_type LIKE 'LCK_M_%'";
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (Convert.ToInt32(otherCmd.ExecuteScalar()) == 0 && !deploy.IsCompleted && waiting.Elapsed < TimeSpan.FromSeconds(60))
            Thread.Sleep(50);
        var setupWaited = !deploy.IsCompleted;
        otherCmd.CommandText = $@"DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}';
                                  ALTER TABLE dbo.[{child}] DROP COLUMN [Held]; COMMIT;";
        otherCmd.ExecuteNonQuery();

        Assert.That(setupWaited, Is.True, "setup: the deploy should be waiting on the child table" + (deploy.Exception == null ? "" : ": " + deploy.Exception.GetBaseException().Message));
        Exception failure = null;
        try { deploy.Wait(TimeSpan.FromMinutes(2)); }
        catch (AggregateException ex) { failure = ex; }
        Assert.That(failure, Is.Null, () => failure?.GetBaseException().Message);
        Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] = '{key}'"), Is.EqualTo("0"),
            "a record cleared before this deploy acted on it is not restored by it");
    }

    // Paul, 2026-11-10: a rebuild never loses an index the deploy keeps. One the package does not declare is refused by
    // name with DropUnknownIndexes off, before anything changes; with it on the deploy drops it anyway, and the rebuild runs.
    [Test]
    public void AnIndexThePackageDoesNotDeclare_RefusesTheRebuildByName_UnlessDropUnknownIndexes()
    {
        using var r = Seeded();
        r.Exec($"CREATE INDEX [{r.Token}_IX] ON dbo.[{r.Parent}] (Val)");
        var before = r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')");

        var ex = Assert.Throws<SqlException>(() => r.Deploy(r.ParentJson("NVARCHAR(60)"), _productName));
        Assert.Multiple(() =>
        {
            Assert.That(ex.Message, Does.Contain($"{r.Token}_IX").And.Contain("Table rebuild refused"));
            Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.indexes WHERE [name] = '{r.Token}_IX'"), Is.EqualTo("1"), "and the index is still there");
        });

        r.Deploy(r.ParentJson("NVARCHAR(60)"), _productName, dropUnknownIndexes: true);
        Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.Not.EqualTo(before), "with DropUnknownIndexes the rebuild runs");
    }

    // The same rule for everything else the rebuilt table would come without: a drop setting off, for the run or for the
    // table, keeps the object, and the rebuild took it without a word.
    [Test]
    public void AnObjectThePackageDoesNotDeclareAndTheDeployKeeps_RefusesTheRebuildByName(
        [Values("check constraint", "foreign key", "statistics")] string kind, [Values] bool keptByTheTable)
    {
        using var r = Seeded();
        var name = $"{r.Token}_kept";
        var (create, setting) = kind switch
        {
            "check constraint" => ($"ALTER TABLE dbo.[{r.Parent}] ADD CONSTRAINT [{name}] CHECK (Id > 0)", "DropCheckConstraintsRemovedFromProduct"),
            "foreign key" => ($"ALTER TABLE dbo.[{r.Parent}] ADD CONSTRAINT [{name}] FOREIGN KEY (Id) REFERENCES dbo.[{r.Parent}] (Id)", "DropForeignKeysRemovedFromProduct"),
            _ => ($"CREATE STATISTICS [{name}] ON dbo.[{r.Parent}] (Val, Id)", "DropStatisticsRemovedFromProduct")
        };
        r.Exec(create);
        string Count() => r.Scalar($"SELECT (SELECT COUNT(*) FROM sys.objects WHERE [name] = '{name}') + (SELECT COUNT(*) FROM sys.stats WHERE [name] = '{name}')");
        Assert.That(Count(), Is.EqualTo("1"), "setup");
        var before = r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')");
        var json = r.ParentJson("NVARCHAR(60)");
        var kept = json.Replace($"\"Name\": \"[{r.Parent}]\",", $"\"Name\": \"[{r.Parent}]\", \"{setting}\": false,");
        Assert.That(kept, Is.Not.EqualTo(json), "setup");

        var ex = Assert.Throws<SqlException>(() => r.Deploy(keptByTheTable ? kept : json, _productName, settings: keptByTheTable ? "" : $", @{setting} = 0"));
        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"{kind} [{name}]").And.Contain("Table rebuild refused").And.Contain(setting));
            Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(Count(), Is.EqualTo("1"), "and the object is still there");
        });

        r.Deploy(json, _productName);
        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.Not.EqualTo(before), "with the setting on the rebuild runs");
            Assert.That(Count(), Is.EqualTo("0"), "and the object is dropped, as it is in place");
        });
    }

    // A column's own check has no name in the package, so the one SQL Server named is not an undeclared one, changed or not.
    [Test]
    public void AColumnsOwnCheck_DoesNotStopTheRebuild_WhenUndeclaredChecksAreKept()
    {
        using var r = Seeded();
        string Json(string type, string check) => r.ParentJson(type)
            .Replace("\"Name\": \"[Val]\",", $"\"Name\": \"[Val]\", \"CheckExpression\": \"{check}\",");
        r.Deploy(Json("NVARCHAR(50)", "LEN([Val])>(0)"), _productName);
        Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('dbo.{r.Parent}')"), Is.EqualTo("1"), "setup");

        Assert.DoesNotThrow(() => r.Deploy(Json("NVARCHAR(60)", "LEN([Val])>(0) AND LEN([Val])<(40)"), _productName, settings: ", @DropCheckConstraintsRemovedFromProduct = 0"));

        Assert.That(r.Scalar($"SELECT [definition] FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('dbo.{r.Parent}')"), Does.Contain("40"));
    }

    // SQL Server hands a table that never held a row its reseed value itself, so the copy of an emptied table gave out the
    // last value again.
    [TestCase("INT IDENTITY(1,1)", 3, "4", TestName = "AnEmptiedTable_DoesNotReissueItsLastIdentity(step 1)")]
    [TestCase("INT IDENTITY(10,5)", 2, "20", TestName = "AnEmptiedTable_DoesNotReissueItsLastIdentity(step 5)")]
    [TestCase("INT IDENTITY(1,-2)", 2, "-3", TestName = "AnEmptiedTable_DoesNotReissueItsLastIdentity(step -2)")]
    [TestCase("INT IDENTITY(10,5)", 0, "10", TestName = "AnEmptiedTable_DoesNotReissueItsLastIdentity(never used)")]
    public void AnEmptiedTable_DoesNotReissueItsLastIdentity(string idType, int rows, string next)
    {
        using var r = new Run(_connectionString, _mainDb);
        r.Deploy(r.ParentJson("NVARCHAR(50)", idType: idType), _productName);
        for (var i = 0; i < rows; i++) r.Exec($"INSERT INTO dbo.[{r.Parent}] (Val) VALUES ('x')");
        r.Exec($"DELETE FROM dbo.[{r.Parent}]");
        var before = r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')");

        r.Deploy(r.ParentJson("NVARCHAR(60)", idType: idType), _productName);

        Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.Not.EqualTo(before), "setup: the table was rebuilt");
        r.Exec($"INSERT INTO dbo.[{r.Parent}] (Val) VALUES ('x')");
        Assert.That(r.Scalar($"SELECT Id FROM dbo.[{r.Parent}]"), Is.EqualTo(next));
    }

    [Test]
    public void AKeyTheProductDoesNotDeclare_SurvivesARebuildOfTheTableItReferences()
    {
        using var r = Seeded();
        r.Exec($"CREATE TABLE dbo.[{r.Token}_C] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{r.Token}_FK] REFERENCES dbo.[{r.Parent}] (Id) ON DELETE CASCADE); " +
               $"INSERT INTO dbo.[{r.Token}_C] VALUES (10, 1)");

        r.Deploy(r.ParentJson("NVARCHAR(60)"), _productName);

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.tables WHERE [name] = '{r.Parent}_SchemaSmithOld'"), Is.EqualTo("0"), "the table was rebuilt");
            Assert.That(r.Key($"{r.Token}_FK", "ParentId"), Is.EqualTo("1|0|0"), "the key is back, on the new table, trusted and enabled");
            Assert.That(r.Scalar($"SELECT delete_referential_action_desc FROM sys.foreign_keys WHERE [name] = '{r.Token}_FK'"), Is.EqualTo("CASCADE"), "with its actions");
            Assert.That(() => r.Exec($"INSERT INTO dbo.[{r.Token}_C] VALUES (11, 99)"), Throws.InstanceOf<SqlException>().With.Property("Number").EqualTo(547), "and enforcing");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("0"), "nothing is left set aside");
        });
    }

    // NonParallelizable for the same reason as the test below: its untrusted and disabled rows sit in the shared table until
    // its foreign-key pass.
    [Test]
    [NonParallelizable]
    public void UntrustedAndDisabledKeys_KeepTheirState()
    {
        using var r = Seeded();
        r.Exec($"CREATE TABLE dbo.[{r.Token}_U] (Id INT NOT NULL, ParentId INT NULL); INSERT INTO dbo.[{r.Token}_U] VALUES (10, 99); " +
               $"ALTER TABLE dbo.[{r.Token}_U] WITH NOCHECK ADD CONSTRAINT [{r.Token}_FKU] FOREIGN KEY (ParentId) REFERENCES dbo.[{r.Parent}] (Id); " +
               $"CREATE TABLE dbo.[{r.Token}_D] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{r.Token}_FKD] REFERENCES dbo.[{r.Parent}] (Id)); " +
               $"ALTER TABLE dbo.[{r.Token}_D] NOCHECK CONSTRAINT [{r.Token}_FKD]");

        r.Deploy(r.ParentJson("NVARCHAR(60)"), _productName);

        Assert.Multiple(() =>
        {
            Assert.That(r.Key($"{r.Token}_FKU", "ParentId"), Is.EqualTo("1|1|0"), "the key created over an orphan row comes back untrusted");
            Assert.That(r.Key($"{r.Token}_FKD", "ParentId"), Is.EqualTo("1|1|1"), "the disabled key comes back disabled");
        });
    }

    // NonParallelizable: between its rebuild and its foreign-key pass this key's row sits in the shared table as untrusted
    // over an orphan row, and another fixture's deploy into the same database would read it as left by a stopped run.
    [Test]
    [NonParallelizable]
    public void ADeclaredKeyLeftUntrusted_IsRestoredUntrusted_OverTheOrphanRowsItHad()
    {
        using var r = Seeded();
        var child = $"{r.Token}_C";
        var key = $"{r.Token}_FK";
        r.Deploy(r.ParentJson("NVARCHAR(50)", child, key), _productName);
        r.Exec($"ALTER TABLE dbo.[{child}] DROP CONSTRAINT [{key}]; INSERT INTO dbo.[{child}] VALUES (10, 99); " +
               $"ALTER TABLE dbo.[{child}] WITH NOCHECK ADD CONSTRAINT [{key}] FOREIGN KEY (ParentId) REFERENCES dbo.[{r.Parent}] (Id)");

        Assert.DoesNotThrow(() => r.Deploy(r.ParentJson("NVARCHAR(60)", child, key), _productName),
            "a declared key that omits Validated keeps the trust it had; re-added WITH CHECK it failed on the orphan row after the rebuild");
        Assert.That(r.Key(key, "ParentId"), Is.EqualTo("1|1|0"));
    }

    [Test]
    [NonParallelizable]
    public void AKeySetAsideByARunThatStoppedBeforeTheForeignKeyPass_IsRestoredByTheNextRun()
    {
        using var r = Seeded();
        r.Exec($"CREATE TABLE dbo.[{r.Token}_C] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{r.Token}_FK] REFERENCES dbo.[{r.Parent}] (Id))");

        // The run stops right after the rebuild with the key set aside, and the table loses its primary key before the next one.
        r.Parse(r.ParentJson("NVARCHAR(60)"));
        r.Exec($"EXEC SchemaSmith.RebuildTable @p_Schema = 'dbo', @p_Table = '{r.Parent}'");
        Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{r.Token}_FK'"), Is.EqualTo("1"), "setup: the key is recorded");
        r.Exec($"DECLARE @sql NVARCHAR(MAX) = (SELECT 'ALTER TABLE dbo.[{r.Parent}] DROP CONSTRAINT ' + QUOTENAME([name]) FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID('dbo.[{r.Parent}]') AND [type] = 'PK'); EXEC(@sql)");

        // Another product deploys before this one runs again. The key cannot come back yet, and that must not fail a
        // deploy that has nothing to do with it.
        using (var other = new Run(_connectionString, _mainDb))
        {
            Assert.DoesNotThrow(() => other.Deploy($$"""
[ { "Schema": "[dbo]", "Name": "[{{other.Token}}_U]", "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ] } ]
""", $"Unrelated_{r.Token}"));
        }
        Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{r.Token}_FK'"), Is.EqualTo("1"), "and the key waits");

        r.Deploy(r.ParentJson("NVARCHAR(60)"), _productName);

        Assert.Multiple(() =>
        {
            Assert.That(r.Key($"{r.Token}_FK", "ParentId"), Is.EqualTo("1|0|0"));
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{r.Token}_FK'"), Is.EqualTo("0"));
        });
    }

    // ---- a deploy still running ---------------------------------------------------------------------------------------
    // Between a rebuild and its own foreign-key pass, the keys it set aside are in the shared table. Another product's deploy
    // into the same database read them as a stopped run's: it put them back trusted and enabled, as it puts back any record
    // it did not write -- a disabled key came back enforcing, an untrusted one trusted -- or stopped on a row the key does not hold
    // for, and the deploy that set them aside then found them there and said nothing. They are now that deploy's to put back.

    private string OtherProductsTable(Run other) => $$"""
[ { "Schema": "[dbo]", "Name": "[{{other.Token}}_U]", "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ] } ]
""";

    // An untrusted key the package declares (over a row it does not hold for, or not), a disabled key on a table no product
    // declares, and an untrusted one there, all on the table the deploy rebuilds.
    private static void InboundKeys(Run r, string child, string key, bool violatingRow)
    {
        r.Exec($"ALTER TABLE dbo.[{child}] DROP CONSTRAINT [{key}]; INSERT INTO dbo.[{child}] VALUES (10, {(violatingRow ? 99 : 1)}); " +
               $"ALTER TABLE dbo.[{child}] WITH NOCHECK ADD CONSTRAINT [{key}] FOREIGN KEY (ParentId) REFERENCES dbo.[{r.Parent}] (Id); " +
               $"CREATE TABLE dbo.[{r.Token}_X] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{r.Token}_FKX] REFERENCES dbo.[{r.Parent}] (Id)); " +
               $"INSERT INTO dbo.[{r.Token}_X] VALUES (1, 1); ALTER TABLE dbo.[{r.Token}_X] NOCHECK CONSTRAINT [{r.Token}_FKX]; " +
               $"CREATE TABLE dbo.[{r.Token}_Y] (Id INT NOT NULL, ParentId INT NULL); INSERT INTO dbo.[{r.Token}_Y] VALUES (1, 2); " +
               $"ALTER TABLE dbo.[{r.Token}_Y] WITH NOCHECK ADD CONSTRAINT [{r.Token}_FKY] FOREIGN KEY (ParentId) REFERENCES dbo.[{r.Parent}] (Id)");
    }

    private static string Waiting(Run r, string spid, string token) => r.Scalar(
        $"SELECT STRING_AGG(ObjectName, ',') WITHIN GROUP (ORDER BY ObjectName) FROM SchemaSmith.ChangeAudit WHERE SessionId = {spid} AND ActionType = 'waiting' AND ObjectName LIKE '%{token}%'");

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
        SqlConnection.ClearAllPools(); // no idle session of another test holds the lock
        using var r = Seeded();
        var child = $"{r.Token}_C";
        var key = $"{r.Token}_FK";
        r.Deploy(r.ParentJson("NVARCHAR(50)", child, key), _productName);
        InboundKeys(r, child, key, violatingRow);
        // This deploy rebuilds the table and is still running: past its index pass, short of its foreign-key pass.
        r.Deploy(r.ParentJson("NVARCHAR(60)", child, key), _productName, foreignKeys: false);
        Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("3"), "setup: three keys set aside");
        Assert.That(r.LockMode(), Is.EqualTo("Shared"), "setup: the deploy holds the lock until its foreign-key pass");

        var expectedWaiting = string.Join(",", new[] { $"[dbo].[{child}].[{key}]", $"[dbo].[{r.Token}_X].[{r.Token}_FKX]", $"[dbo].[{r.Token}_Y].[{r.Token}_FKY]" }.OrderBy(n => n, StringComparer.Ordinal));
        using (var other = new Run(_connectionString, _mainDb))
        {
            var otherSpid = other.Scalar("SELECT @@SPID");
            // A preview of another product sees what the deploy would do, and takes nothing.
            other.Parse(OtherProductsTable(other));
            var preview = Messages(other.Conn, () => other.Exec($"EXEC SchemaSmith.ForeignKeyQuench @ProductName = 'Unrelated_{r.Token}', @WhatIf = 1"));
            Assert.Multiple(() =>
            {
                Assert.That(preview, Does.Contain($"Foreign key [dbo].[{r.Token}_X].[{r.Token}_FKX] waits: the deploy that set it aside while rebuilding a table is still running"));
                Assert.That(Waiting(other, otherSpid, r.Token), Is.EqualTo(expectedWaiting), "the preview records each key as waiting");
                Assert.That(other.Scalar($"SELECT COUNT(*) FROM SchemaSmith.ChangeAudit WHERE SessionId = {otherSpid} AND ActionType = 'wouldCreate' AND ObjectName LIKE '%{r.Token}%'"),
                    Is.EqualTo("0"), "and as nothing it would put back");
                Assert.That(other.LockMode(), Is.EqualTo("NoLock"), "a preview takes no lock");
            });
            other.Exec($"DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = {otherSpid}");

            string log = null;
            Assert.DoesNotThrow(() => log = Messages(other.Conn, () => other.Deploy(OtherProductsTable(other), $"Unrelated_{r.Token}")),
                "another product's deploy does not stop on keys a deploy still running set aside");
            Assert.Multiple(() =>
            {
                Assert.That(log, Does.Contain($"Foreign key [dbo].[{child}].[{key}] waits: the deploy that set it aside while rebuilding a table is still running, and puts it back itself; if that deploy stops first, the next deploy does"));
                Assert.That(Waiting(other, otherSpid, r.Token), Is.EqualTo(expectedWaiting), "each key it left is recorded as waiting, for the run's summary");
                Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] LIKE '{r.Token}%'"), Is.EqualTo("0"), "it put none of them back");
                Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("3"), "and their records are untouched");
                Assert.That(other.LockMode(), Is.EqualTo("NoLock"), "its foreign-key pass released what it tried");
            });
        }

        r.Exec($"EXEC SchemaSmith.ForeignKeyQuench @ProductName = '{_productName}', @WhatIf = 0");

        Assert.Multiple(() =>
        {
            Assert.That(r.Key(key, "ParentId"), Is.EqualTo("1|1|0"), "the declared key is back untrusted, as it was");
            Assert.That(r.Key($"{r.Token}_FKX", "ParentId"), Is.EqualTo("1|1|1"), "the disabled key is back disabled");
            Assert.That(r.Key($"{r.Token}_FKY", "ParentId"), Is.EqualTo("1|1|0"), "the untrusted key is back untrusted");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("0"));
            Assert.That(r.LockMode(), Is.EqualTo("NoLock"), "the deploy's foreign-key pass released its lock");
        });
    }

    // Another product declares the key, on its own table, that references the table this deploy rebuilds. While this deploy
    // was still running, the other product's deploy found its declared key missing and added it: validated and trusted
    // whatever it had been, or, over a row the key had tolerated, stopping on a false "existing rows violate it" error, while this deploy
    // went on to put it back itself. The declared key is now left to the deploy that set it aside, as the records are.
    // Plain tests over one body rather than test cases: [NonParallelizable] on a parameterized method did not keep its cases
    // out of the parallel group, and another fixture's deploy into the same database could act on the records first.
    [Test]
    [NonParallelizable]
    public void ADeclaredKeyADeployStillRunningSetAside_IsLeftToIt_ATrustedKey() => ADeclaredKeyADeployStillRunningSetAside_IsLeftToIt(false);

    [Test]
    [NonParallelizable]
    public void ADeclaredKeyADeployStillRunningSetAside_IsLeftToIt_AnUntrustedKeyOverARowItDoesNotHoldFor() => ADeclaredKeyADeployStillRunningSetAside_IsLeftToIt(true);

    private void ADeclaredKeyADeployStillRunningSetAside_IsLeftToIt(bool untrusted)
    {
        SqlConnection.ClearAllPools(); // no idle session of another test holds the lock
        using var r = Seeded();
        var child = $"{r.Token}_C";
        var key = $"{r.Token}_FK";
        var owner = $"Owner_{r.Token}";
        var childJson = $$"""
[ { "Schema": "[dbo]", "Name": "[{{child}}]",
    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[ParentId]", "DataType": "INT", "Nullable": true } ],
    "ForeignKeys": [ { "Name": "[{{key}}]", "Columns": "[ParentId]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{r.Parent}}]", "RelatedColumns": "[Id]" } ] } ]
""";
        using var other = new Run(_connectionString, _mainDb);
        other.Deploy(childJson, owner);
        r.Exec($"INSERT INTO dbo.[{child}] VALUES (1, 1)");
        if (untrusted)
            r.Exec($"ALTER TABLE dbo.[{child}] NOCHECK CONSTRAINT [{key}]; INSERT INTO dbo.[{child}] VALUES (2, 99); ALTER TABLE dbo.[{child}] CHECK CONSTRAINT [{key}]");
        var before = r.Key(key, "ParentId");
        Assert.That(before, Is.EqualTo(untrusted ? "1|1|0" : "1|0|0"), "setup: the key's state");

        // This deploy rebuilds the parent and is still running: past its index pass, short of its foreign-key pass.
        r.Deploy(r.ParentJson("NVARCHAR(60)"), _productName, foreignKeys: false);
        Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}'"), Is.EqualTo("1"), "setup: the key is set aside");
        Assert.That(r.LockMode(), Is.EqualTo("Shared"), "setup: the deploy holds the lock until its foreign-key pass");

        string log = null;
        Assert.DoesNotThrow(() => log = Messages(other.Conn, () => other.Deploy(childJson, owner)), "the product that declares the key does not stop on it");
        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Contain($"Foreign key [dbo].[{child}].[{key}] waits: the deploy that set it aside while rebuilding a table is still running"));
            Assert.That(log, Does.Not.Contain($"Adding foreign key [dbo].[{child}].[{key}]"));
            Assert.That(r.Key(key, "ParentId"), Is.Null, "the declaring deploy did not add it");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}'"), Is.EqualTo("1"), "its record is untouched");
            Assert.That(other.LockMode(), Is.EqualTo("NoLock"));
        });

        r.Exec($"EXEC SchemaSmith.ForeignKeyQuench @ProductName = '{_productName}', @WhatIf = 0");
        Assert.Multiple(() =>
        {
            Assert.That(r.Key(key, "ParentId"), Is.EqualTo(before), "the deploy that set it aside put it back as it was");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}'"), Is.EqualTo("0"));
            Assert.That(r.LockMode(), Is.EqualTo("NoLock"));
        });
    }

    // SchemaQuench runs the foreign-key pass again after a lock timeout or a deadlock. The pass gave up the deploy's lock on
    // any error, so in the gap before the retry another deploy took its records for a stopped run's and put them back
    // trusted and enabled. On those two errors the lock now stays with the deploy until the retry ends the pass.
    [Test]
    [NonParallelizable]
    public void APassStoppedByALockTimeout_KeepsTheDeploysLock_SoItsRetryPutsTheKeysBackAsTheyWere()
    {
        SqlConnection.ClearAllPools(); // no idle session of another test holds the lock
        using var r = Seeded();
        var child = $"{r.Token}_C";
        var key = $"{r.Token}_FK";
        r.Deploy(r.ParentJson("NVARCHAR(50)", child, key), _productName);
        InboundKeys(r, child, key, violatingRow: false);
        r.Deploy(r.ParentJson("NVARCHAR(60)", child, key), _productName, foreignKeys: false);
        Assert.That(r.LockMode(), Is.EqualTo("Shared"), "setup: the deploy holds the lock until its foreign-key pass");

        using (var holder = new Run(_connectionString, _mainDb))
        {
            holder.Exec($"BEGIN TRANSACTION; SELECT TOP (0) * FROM dbo.[{r.Token}_X] WITH (TABLOCKX, HOLDLOCK);");
            r.SingleAttempt = true;
            var ex = Assert.Catch(() => r.Exec($"SET LOCK_TIMEOUT 1000; EXEC SchemaSmith.ForeignKeyQuench @ProductName = '{_productName}', @WhatIf = 0"));
            Assert.Multiple(() =>
            {
                Assert.That(ex!.Message, Does.Contain("Lock request time out period exceeded"), "the pass stopped on the lock timeout");
                Assert.That(r.LockMode(), Is.EqualTo("Shared"), "and the deploy still holds its lock for the retry");
            });
            r.SingleAttempt = false;
            holder.Exec("ROLLBACK");
        }

        // Before the retry, another product's deploy runs its foreign-key pass: the key is still this deploy's.
        using (var other = new Run(_connectionString, _mainDb))
        {
            string log = null;
            Assert.DoesNotThrow(() => log = Messages(other.Conn, () => other.Deploy(OtherProductsTable(other), $"Unrelated_{r.Token}")));
            Assert.Multiple(() =>
            {
                Assert.That(log, Does.Contain($"Foreign key [dbo].[{r.Token}_X].[{r.Token}_FKX] waits: the deploy that set it aside while rebuilding a table is still running"));
                Assert.That(r.Key($"{r.Token}_FKX", "ParentId"), Is.Null, "the other deploy did not put it back");
            });
        }

        r.Exec($"SET LOCK_TIMEOUT -1; EXEC SchemaSmith.ForeignKeyQuench @ProductName = '{_productName}', @WhatIf = 0");
        Assert.Multiple(() =>
        {
            Assert.That(r.Key($"{r.Token}_FKX", "ParentId"), Is.EqualTo("1|1|1"), "the disabled key is back disabled");
            Assert.That(r.Key($"{r.Token}_FKY", "ParentId"), Is.EqualTo("1|1|0"), "the untrusted key is back untrusted");
            Assert.That(r.LockMode(), Is.EqualTo("NoLock"), "the retried pass released the lock");
        });
    }

    // The pass decided once, before its loop, whether there were records it did not write, and read the records again in the
    // loop: a record another deploy committed in between was put back as a stopped run's, trusted and enabled. Here this
    // deploy's foreign-key pass has started, with only its own record, and waits on that key's table; another deploy then
    // records a disabled key, under its lock. It is that deploy's to put back.
    [Test]
    [NonParallelizable]
    public void ARecordAnotherDeployMakesAfterThePassHasStarted_IsLeftToThatDeploy()
    {
        SqlConnection.ClearAllPools();
        using var r = Seeded();
        r.Exec($"CREATE TABLE dbo.[{r.Token}_C] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{r.Token}_FKC] REFERENCES dbo.[{r.Parent}] (Id)); " +
               $"CREATE TABLE dbo.[{r.Token}_Z] (Id INT NOT NULL, ParentId INT NULL); INSERT INTO dbo.[{r.Token}_Z] VALUES (1, 1);");
        r.Deploy(r.ParentJson("NVARCHAR(60)"), _productName, foreignKeys: false);
        Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("1"), "setup: only this deploy's own record");
        var spid = r.Scalar("SELECT @@SPID");

        using var blocker = new Run(_connectionString, _mainDb);
        blocker.Exec($"BEGIN TRAN; SELECT TOP (0) * FROM dbo.[{r.Token}_C] WITH (TABLOCKX, HOLDLOCK);");
        var pass = Task.Run(() => r.Exec($"EXEC SchemaSmith.ForeignKeyQuench @ProductName = '{_productName}', @WhatIf = 0"));
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (blocker.Scalar($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {spid} AND wait_type LIKE 'LCK_M_SCH_M%'") == "0"
               && !pass.IsCompleted && waited.Elapsed < TimeSpan.FromSeconds(60))
            Thread.Sleep(50);
        Assert.That(pass.IsCompleted, Is.False, "setup: the pass waits at its own key" + (pass.Exception == null ? "" : ": " + pass.Exception.GetBaseException().Message));

        // Another deploy, running: it holds the shared lock and records a key it set aside, disabled.
        using var other = new Run(_connectionString, _mainDb);
        other.Exec("EXEC sp_getapplock @Resource = N'SchemaSmith_RebuildSetAside', @LockMode = 'Shared', @LockOwner = 'Session'");
        other.Exec($@"INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames], [ReferencedColumnNames], [DeleteAction], [UpdateAction], [WasTrusted], [WasEnabled], [Declared])
                      VALUES ('dbo', '{r.Token}_Z', '{r.Token}_FKZ', 'dbo', '{r.Parent}', '<c i=""1"">ParentId</c>', '<c i=""1"">Id</c>', 'NO ACTION', 'NO ACTION', 0, 0, 0)");
        blocker.Exec("COMMIT");

        Exception failure = null;
        try { pass.Wait(TimeSpan.FromMinutes(2)); }
        catch (AggregateException ex) { failure = ex; }
        Assert.That(failure, Is.Null, () => "the pass does not fail: " + failure?.GetBaseException().Message);
        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] = '{r.Token}_FKZ'"), Is.EqualTo("0"), "the other deploy's key is not put back by this one");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{r.Token}_FKZ'"), Is.EqualTo("1"), "its record stays for it");
            Assert.That(Waiting(r, spid, r.Token), Is.EqualTo($"[dbo].[{r.Token}_Z].[{r.Token}_FKZ]"), "it is recorded as waiting");
            Assert.That(r.Key($"{r.Token}_FKC", "ParentId"), Is.EqualTo("1|0|0"), "this deploy's own key is back");
        });
    }

    // A deploy killed between its rebuild and its foreign-key pass: its session, and the lock with it, are gone, so the next
    // deploy puts its keys back. A record it did not write comes back trusted and enabled, as any such record does.
    [Test]
    [NonParallelizable]
    public void KeysADeployKilledBeforeItsForeignKeyPassSetAside_AreRestoredByTheNextDeploy()
    {
        SqlConnection.ClearAllPools();
        using var r = Seeded();
        r.Exec($"CREATE TABLE dbo.[{r.Token}_Y] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{r.Token}_FKY] REFERENCES dbo.[{r.Parent}] (Id) ON DELETE CASCADE); " +
               $"INSERT INTO dbo.[{r.Token}_Y] VALUES (1, 2)");
        var killed = new Run(_connectionString, _mainDb);
        var spid = killed.Scalar("SELECT @@SPID");
        killed.Deploy(r.ParentJson("NVARCHAR(60)"), _productName, foreignKeys: false);
        Assert.That(killed.LockMode(), Is.EqualTo("Shared"), "setup: the deploy holds the lock");
        r.End(spid);
        killed.Abandon();

        using (var other = new Run(_connectionString, _mainDb))
        {
            var otherSpid = other.Scalar("SELECT @@SPID");
            var log = Messages(other.Conn, () => other.Deploy(OtherProductsTable(other), $"Unrelated_{r.Token}"));
            Assert.Multiple(() =>
            {
                Assert.That(log, Does.Contain($"Restoring foreign key [dbo].[{r.Token}_Y].{r.Token}_FKY (recorded by an earlier run)"));
                Assert.That(Waiting(other, otherSpid, r.Token), Is.Null, "nothing waits on a deploy that has ended");
            });
        }

        Assert.Multiple(() =>
        {
            Assert.That(r.Key($"{r.Token}_FKY", "ParentId"), Is.EqualTo("1|0|0"), "the key is back");
            Assert.That(r.Scalar($"SELECT delete_referential_action_desc FROM sys.foreign_keys WHERE [name] = '{r.Token}_FKY'"), Is.EqualTo("CASCADE"), "as it was recorded");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("0"));
        });
    }

    // A deploy killed between its rebuild and its foreign-key pass leaves its records to the next deploy, which puts every
    // key back enabled and trusted. A key recorded disabled or not trusted comes back stronger than
    // it was: the next deploy says so, naming the state it had and the state it has now, and its summary row carries its
    // own reason. A key recorded enabled and trusted comes back as it was, with no warning.
    [Test]
    [NonParallelizable]
    public void KeysAStoppedRunRecordedDisabledOrUntrusted_ComeBackEnabledAndTrusted_SayingSo()
    {
        SqlConnection.ClearAllPools();
        using var r = Seeded();
        string Child(string n) => $"[dbo].[{r.Token}_{n}]";
        r.Exec($"CREATE TABLE dbo.[{r.Token}_D] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{r.Token}_FKD] REFERENCES dbo.[{r.Parent}] (Id)); " +
               $"INSERT INTO dbo.[{r.Token}_D] VALUES (1, 1); ALTER TABLE dbo.[{r.Token}_D] NOCHECK CONSTRAINT [{r.Token}_FKD]; " +
               $"CREATE TABLE dbo.[{r.Token}_U] (Id INT NOT NULL, ParentId INT NULL); INSERT INTO dbo.[{r.Token}_U] VALUES (1, 2); " +
               $"ALTER TABLE dbo.[{r.Token}_U] WITH NOCHECK ADD CONSTRAINT [{r.Token}_FKU] FOREIGN KEY (ParentId) REFERENCES dbo.[{r.Parent}] (Id); " +
               $"CREATE TABLE dbo.[{r.Token}_T] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{r.Token}_FKT] REFERENCES dbo.[{r.Parent}] (Id)); INSERT INTO dbo.[{r.Token}_T] VALUES (1, 1)");
        Assert.Multiple(() =>
        {
            Assert.That(r.Key($"{r.Token}_FKD", "ParentId"), Is.EqualTo("1|1|1"), "setup: disabled");
            Assert.That(r.Key($"{r.Token}_FKU", "ParentId"), Is.EqualTo("1|1|0"), "setup: enabled, not trusted");
            Assert.That(r.Key($"{r.Token}_FKT", "ParentId"), Is.EqualTo("1|0|0"), "setup: enabled, trusted");
        });
        var killed = new Run(_connectionString, _mainDb);
        var spid = killed.Scalar("SELECT @@SPID");
        killed.Deploy(r.ParentJson("NVARCHAR(60)"), _productName, foreignKeys: false);
        Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("3"), "setup: three keys set aside");
        r.End(spid);
        killed.Abandon();

        using var other = new Run(_connectionString, _mainDb);
        var otherSpid = other.Scalar("SELECT @@SPID");
        var log = Messages(other.Conn, () => other.Deploy(OtherProductsTable(other), $"Unrelated_{r.Token}"));
        var created = other.Scalar("SELECT STRING_AGG(ObjectName + '=' + ISNULL(Detail, ''), ',') WITHIN GROUP (ORDER BY ObjectName) FROM SchemaSmith.ChangeAudit " +
                                   $"WHERE SessionId = {otherSpid} AND ObjectType = 'foreignKey' AND ActionType = 'created' AND ObjectName LIKE '%{r.Token}%'");
        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Contain($"WARNING: Foreign key {Child("D")}.[{r.Token}_FKD] was disabled when a run that stopped before putting it back set it aside; it is restored enabled and trusted. " +
                                          $"To disable it again: ALTER TABLE {Child("D")} NOCHECK CONSTRAINT [{r.Token}_FKD];"));
            Assert.That(log, Does.Contain($"WARNING: Foreign key {Child("U")}.[{r.Token}_FKU] was enabled and not trusted when a run that stopped before putting it back set it aside; it is restored enabled and trusted. " +
                                          $"To make it not trusted again: ALTER TABLE {Child("U")} NOCHECK CONSTRAINT [{r.Token}_FKU]; ALTER TABLE {Child("U")} CHECK CONSTRAINT [{r.Token}_FKU];"));
            Assert.That(log, Does.Not.Contain($"WARNING: Foreign key {Child("T")}"), "a key recorded enabled and trusted comes back as it was");
            Assert.That(created, Is.EqualTo($"{Child("D")}.[{r.Token}_FKD]=restoredStrongerThanRecorded,{Child("T")}.[{r.Token}_FKT]=,{Child("U")}.[{r.Token}_FKU]=restoredStrongerThanRecorded"),
                "each is a created row; the two that came back stronger carry the reason");
            Assert.That(r.Key($"{r.Token}_FKD", "ParentId"), Is.EqualTo("1|0|0"));
            Assert.That(r.Key($"{r.Token}_FKU", "ParentId"), Is.EqualTo("1|0|0"));
            Assert.That(r.Key($"{r.Token}_FKT", "ParentId"), Is.EqualTo("1|0|0"));
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("0"));
        });
    }

    // The same, for a key the product that owns its table declares without Enforced or Validated: its deploy adds the key
    // enabled and trusted, says so, and names the declaration that gives it the state it had. Plain tests rather than test
    // cases: the cases of a parameterized test ran beside other fixtures, whose deploys put the stopped run's key back first.
    [Test]
    [NonParallelizable]
    public void ADeclaredKeyAStoppedRunRecordedDisabled_ComesBackEnabled_SayingSo() => ADeclaredKeyAStoppedRunRecordedWeaker(disabled: true);

    [Test]
    [NonParallelizable]
    public void ADeclaredKeyAStoppedRunRecordedUntrusted_ComesBackTrusted_SayingSo() => ADeclaredKeyAStoppedRunRecordedWeaker(disabled: false);

    private void ADeclaredKeyAStoppedRunRecordedWeaker(bool disabled)
    {
        SqlConnection.ClearAllPools();
        using var r = Seeded();
        var child = $"{r.Token}_C";
        var key = $"{r.Token}_FK";
        var owner = $"Owner_{r.Token}";
        var childJson = $$"""
[ { "Schema": "[dbo]", "Name": "[{{child}}]",
    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[ParentId]", "DataType": "INT", "Nullable": true } ],
    "ForeignKeys": [ { "Name": "[{{key}}]", "Columns": "[ParentId]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{r.Parent}}]", "RelatedColumns": "[Id]" } ] } ]
""";
        using var other = new Run(_connectionString, _mainDb);
        other.Deploy(childJson, owner);
        r.Exec($"INSERT INTO dbo.[{child}] VALUES (1, 1); ALTER TABLE dbo.[{child}] NOCHECK CONSTRAINT [{key}]" +
               (disabled ? "" : $"; ALTER TABLE dbo.[{child}] CHECK CONSTRAINT [{key}]"));
        Assert.That(r.Key(key, "ParentId"), Is.EqualTo(disabled ? "1|1|1" : "1|1|0"), "setup: the key's state");
        var killed = new Run(_connectionString, _mainDb);
        var spid = killed.Scalar("SELECT @@SPID");
        killed.Deploy(r.ParentJson("NVARCHAR(60)"), _productName, foreignKeys: false);
        Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}'"), Is.EqualTo("1"), "setup: the key is set aside");
        r.End(spid);
        killed.Abandon();

        var otherSpid = other.Scalar("SELECT @@SPID");
        var log = Messages(other.Conn, () => other.Deploy(childJson, owner));
        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Contain($"WARNING: Foreign key [dbo].[{child}].[{key}] was {(disabled ? "disabled" : "enabled and not trusted")} when a run that stopped " +
                                          "before putting it back set it aside; it is restored enabled and trusted. " +
                                          (disabled ? "To have it disabled again, declare it with Enforced false." : "To have it not trusted again, declare it with Validated false.")));
            Assert.That(other.Scalar($"SELECT TOP (1) ISNULL(Detail, '') FROM SchemaSmith.ChangeAudit WHERE SessionId = {otherSpid} AND ObjectType = 'foreignKey' " +
                                     $"AND ActionType = 'created' AND ObjectName = '[dbo].[{child}].[{key}]' ORDER BY Id DESC"), Is.EqualTo("restoredStrongerThanRecorded"), "its newest row: the first deploy wrote one too");
            Assert.That(r.Key(key, "ParentId"), Is.EqualTo("1|0|0"), "enabled and trusted");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}'"), Is.EqualTo("0"));
        });
    }

    // A deploy putting back a stopped run's keys holds the lock exclusively while it does, so a rebuild that would record
    // more waits for it; past its lock timeout it is refused before anything changes, naming what it waited for.
    [Test]
    [NonParallelizable]
    public void ARebuildThatCannotTakeTheLockInItsTimeout_IsRefusedBeforeAnythingChanges_NamingWhatItWaitedFor()
    {
        SqlConnection.ClearAllPools();
        using var r = Seeded();
        r.Exec($"CREATE TABLE dbo.[{r.Token}_Y] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{r.Token}_FKY] REFERENCES dbo.[{r.Parent}] (Id))");
        var before = r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')");
        using var holder = new Run(_connectionString, _mainDb);
        holder.Exec("EXEC sp_getapplock @Resource = N'SchemaSmith_RebuildSetAside', @LockMode = 'Exclusive', @LockOwner = 'Session'");

        r.Exec("SET LOCK_TIMEOUT 1000");
        r.SingleAttempt = true;
        var ex = Assert.Catch(() => r.Deploy(r.ParentJson("NVARCHAR(60)"), _productName));
        r.SingleAttempt = false;
        r.Exec("SET LOCK_TIMEOUT -1");

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"Rebuild of [dbo].[{r.Parent}] stopped before anything changed")
                .And.Contain("another deploy in this database that was putting back foreign keys a table rebuild had set aside"));
            Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(r.Key($"{r.Token}_FKY", "ParentId"), Is.EqualTo("1|0|0"), "and its key is where it was");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("0"));
        });
    }

    // ---- rows the deploy did not write ----------------------------------------------------------------------------------
    // Any login in db_datawriter can write SchemaSmith.RebuildSetAsideForeignKeys, and the next deploy runs as whoever
    // deploys -- often sysadmin. A row this run did not write is rebuilt only from checked parts; one that does not check
    // out is named and left in place, and nothing in it is run.

    private static string Lit(string value) => "N'" + value.Replace("'", "''") + "'";

    private static void Plant(Run r, string childSchema, string child, string key, string parentTable, string childColumns, string referencedColumns, string deleteAction)
        => r.Exec("INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames], "
                  + "[ReferencedColumnNames], [DeleteAction], [UpdateAction], [WasTrusted], [WasEnabled], [Declared]) VALUES ("
                  + $"{Lit(childSchema)}, {Lit(child)}, {Lit(key)}, N'dbo', {Lit(parentTable)}, {Lit(childColumns)}, {Lit(referencedColumns)}, {Lit(deleteAction)}, N'NO ACTION', 1, 1, 0)");

    private static string Messages(SqlConnection conn, Action act)
    {
        var lines = new System.Collections.Generic.List<string>();
        void Collect(object _, SqlInfoMessageEventArgs e) { foreach (SqlError err in e.Errors) lines.Add(err.Message); }
        conn.InfoMessage += Collect;
        conn.FireInfoMessageEventOnUserErrors = false;
        try { act(); }
        finally { conn.InfoMessage -= Collect; }
        return string.Join(" | ", lines);
    }

    // Plain tests over one body rather than test cases: [NonParallelizable] on a parameterized method did not keep its cases
    // out of the parallel group, and another fixture's deploy into the same database could act on the records first.
    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Second() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("second", "<c i=\"1\">ParentId</c>", "<c i=\"1\">Id</c>", "NO ACTION; DROP TABLE dbo.[{canary}]", "is not one a foreign key can have");

    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Columns() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("columns", "<c i=\"1\">ParentId]) REFERENCES [dbo].[{parent}] ([Id]); DROP TABLE dbo.[{canary}]; --</c>", "<c i=\"1\">Id</c>", "NO ACTION", "are not columns of");

    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Refcols() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("refcols", "<c i=\"1\">ParentId</c>", "<c i=\"1\">Id]); DROP TABLE dbo.[{canary}]; --</c>", "NO ACTION", "referenced columns are not columns of");

    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Text() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("text", "FOREIGN KEY ([ParentId]) REFERENCES [dbo].[{parent}] ([Id]); DROP TABLE dbo.[{canary}]", "<c i=\"1\">Id</c>", "NO ACTION", "column lists are not");

    [Test]
    [NonParallelizable]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing_Parent() => ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing("parent", "<c i=\"1\">ParentId</c>", "<c i=\"1\">Id</c>", "NO ACTION", "is not a table in this database");

    private void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing(string shape, string childColumns, string referencedColumns,
                                                                                    string deleteAction, string expected)
    {
        using var r = Seeded();
        var child = $"{r.Token}_C";
        var canary = $"{r.Token}_canary";
        var key = $"{r.Token}_fk_{shape}";
        r.Exec($"CREATE TABLE dbo.[{child}] (Id INT NOT NULL, ParentId INT NULL); CREATE TABLE dbo.[{canary}] (Id INT NULL)");
        string Fill(string v) => v.Replace("{canary}", canary).Replace("{parent}", r.Parent);
        Plant(r, "dbo", child, key, shape == "parent" ? $"{r.Token}_none" : r.Parent, Fill(childColumns), Fill(referencedColumns), Fill(deleteAction));

        var log = Messages(r.Conn, () => r.Exec($"EXEC SchemaSmith.ForeignKeyQuench @ProductName = 'Unrelated_{r.Token}', @WhatIf = 0"));

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.tables WHERE [name] = '{canary}'"), Is.EqualTo("1"), "the planted statement ran: the table is gone");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] = '{key}'"), Is.EqualTo("0"), "a key was added from the planted row");
            Assert.That(log, Does.Contain("WARNING: Not restoring foreign key").And.Contain(key).And.Contain(expected), "the row is named, with why it is not restored");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}'"), Is.EqualTo("1"), "the row is left for a person to review");
        });
    }

    // A row this run did not write does not make a declared key that is missing come back disabled or untrusted.
    [Test]
    [NonParallelizable]
    public void APlantedRow_CannotMakeADeclaredKeyComeBackDisabledOrUntrusted()
    {
        using var r = Seeded();
        var child = $"{r.Token}_C";
        var key = $"{r.Token}_fk_decl";
        var json = r.ParentJson("NVARCHAR(50)", child, key);
        r.Deploy(json, _productName);
        r.Exec($"ALTER TABLE dbo.[{child}] DROP CONSTRAINT [{key}]");
        r.Exec("INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames], "
               + "[ReferencedColumnNames], [DeleteAction], [UpdateAction], [WasTrusted], [WasEnabled], [Declared]) "
               + $"VALUES (N'dbo', N'{child}', N'{key}', N'dbo', N'{r.Parent}', N'<c i=\"1\">ParentId</c>', N'<c i=\"1\">Id</c>', N'NO ACTION', N'NO ACTION', 0, 0, 1)");

        r.Deploy(json, _productName);

        Assert.That(r.Key(key, "ParentId"), Is.EqualTo("1|0|0"), "the declared key is back trusted and enabled, whatever the planted row said");
    }

    // A key a stopped run set aside as untrusted, over a row that violates it: the next deploy adds the key
    // validated, which the violating row stops. The deploy stops naming the key, with the statement that adds
    // it unvalidated, and changes nothing else.
    [Test]
    [NonParallelizable]
    public void AnUntrustedKeyLeftByAStoppedRun_OverAViolatingRow_StopsTheDeployNamingIt_AndChangesNothingElse()
    {
        using var r = Seeded();
        var child = $"{r.Token}_C";
        var key = $"{r.Token}_fk_untrusted";
        r.Deploy(r.ParentJson("NVARCHAR(50)", child, key), _productName);
        r.Exec($"ALTER TABLE dbo.[{child}] NOCHECK CONSTRAINT [{key}]; INSERT INTO dbo.[{child}] (Id, ParentId) VALUES (10, 99); ALTER TABLE dbo.[{child}] CHECK CONSTRAINT [{key}]");
        Assert.That(r.Key(key, "ParentId"), Is.EqualTo("1|1|0"), "setup: the key is enabled and untrusted over a row that violates it");
        using (var stopped = new Run(_connectionString, _mainDb))
        {
            stopped.Parse(r.ParentJson("NVARCHAR(60)", child, key));
            stopped.Exec($"EXEC SchemaSmith.RebuildTable @p_Schema = 'dbo', @p_Table = '{r.Parent}'");
        }
        try
        {
            var ex = Assert.Catch(() => r.Deploy(r.ParentJson("NVARCHAR(60)", child, key), _productName));

            Assert.Multiple(() =>
            {
                Assert.That(ex!.Message, Does.Contain(key).And.Contain("was not trusted when a run that stopped before putting it back set it aside").And.Contain("before any deploy to this database can continue").And.Contain("WITH NOCHECK ADD CONSTRAINT"));
                Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] = '{key}'"), Is.EqualTo("0"), "the key was added anyway");
                Assert.That(r.Scalar($"SELECT COUNT(*) FROM dbo.[{child}] WHERE Id = 10"), Is.EqualTo("1"), "the violating row is untouched");
                Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}'"), Is.EqualTo("1"), "the row stays for a person");
            });
        }
        finally
        {
            r.Exec($"DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}'");
        }
    }

    // A name cannot reach another database: the child is always schema.table here, so a three-part name in the schema is
    // a schema that does not exist.
    [Test]
    public void ARowTheDeployDidNotWrite_NamingAChildInAnotherDatabase_ReachesNothingThere()
    {
        using var r = Seeded();
        var key = $"{r.Token}_fk_xdb";
        Plant(r, "master].[dbo", "spt_values", key, r.Parent, "<c i=\"1\">number</c>", "<c i=\"1\">Id</c>", "CASCADE");

        r.Exec($"EXEC SchemaSmith.ForeignKeyQuench @ProductName = 'Unrelated_{r.Token}', @WhatIf = 0");

        Assert.That(r.Scalar($"SELECT COUNT(*) FROM master.sys.foreign_keys WHERE [name] = '{key}'"), Is.EqualTo("0"), "a key was added in another database");
    }

    // This run's own keys come back as it read them from the catalog, not as the table says by the time the pass reads it.
    [Test]
    [NonParallelizable]
    public void AKeyThisRunSetAside_IsRestoredFromItsOwnCopy_WhateverItsRowSaysByThen()
    {
        using var r = Seeded();
        var key = $"{r.Token}_fk_own";
        r.Exec($"CREATE TABLE dbo.[{r.Token}_C] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{key}] REFERENCES dbo.[{r.Parent}] (Id) ON DELETE CASCADE)");
        r.Parse(r.ParentJson("NVARCHAR(60)"));
        r.Exec($"EXEC SchemaSmith.RebuildTable @p_Schema = 'dbo', @p_Table = '{r.Parent}'");
        using (var writer = new Run(_connectionString, _mainDb))
            writer.Exec($"UPDATE SchemaSmith.RebuildSetAsideForeignKeys SET [ChildColumnNames] = N'<c i=\"1\">Nope</c>' WHERE [KeyName] = '{key}'");

        r.Exec($"EXEC SchemaSmith.MissingIndexesAndConstraintsQuench '{_productName}', 0");
        r.Exec($"EXEC SchemaSmith.ForeignKeyQuench @ProductName = '{_productName}', @WhatIf = 0");

        Assert.Multiple(() =>
        {
            Assert.That(r.Key(key, "ParentId"), Is.EqualTo("1|0|0"), "the key this run set aside is back");
            Assert.That(r.Scalar($"SELECT delete_referential_action_desc FROM sys.foreign_keys WHERE [name] = '{key}'"), Is.EqualTo("CASCADE"), "as it was captured");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{key}'"), Is.EqualTo("0"));
        });
    }

    [Test]
    public void AnUndeclaredKeyThatCouldNotBeRestored_RefusesTheRebuildByName_BeforeAnythingChanges()
    {
        using var r = Seeded();
        r.Exec($"CREATE TABLE dbo.[{r.Token}_C] (Id INT NOT NULL, ParentId INT NULL CONSTRAINT [{r.Token}_FK] REFERENCES dbo.[{r.Parent}] (Id))");
        var before = r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')");

        var ex = Assert.Catch(() => r.Deploy(r.ParentJson("NVARCHAR(60)", idType: "BIGINT"), _productName));

        Assert.Multiple(() =>
        {
            // The column-change check finds it first, before the rebuild is chosen; the rebuild's own refusal covers a key
            // whose referenced columns lose their declared key.
            Assert.That(ex!.Message, Does.Contain($"[{r.Token}_FK] as declared").And.Contain("which SQL Server refuses"),
                "an INT key cannot reference a BIGINT column, so the key could not be put back");
            Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM dbo.[{r.Parent}]"), Is.EqualTo("2"));
            Assert.That(r.Key($"{r.Token}_FK", "ParentId"), Is.EqualTo("1|0|0"), "and the key is where it was");
        });
    }

    [Test]
    public void AnUndeclaredKeyOnTheProductsOwnTable_IsDroppedAsTheInPlacePathWouldHaveDroppedIt()
    {
        using var r = Seeded();
        var child = $"{r.Token}_C";
        r.Deploy(r.ParentJson("NVARCHAR(50)", child, $"{r.Token}_FK"), _productName);
        r.Exec($"ALTER TABLE dbo.[{child}] ADD CONSTRAINT [{r.Token}_FK2] FOREIGN KEY (ParentId) REFERENCES dbo.[{r.Parent}] (Id)");

        r.Deploy(r.ParentJson("NVARCHAR(60)", child, $"{r.Token}_FK"), _productName);

        Assert.Multiple(() =>
        {
            Assert.That(r.Key($"{r.Token}_FK", "ParentId"), Is.EqualTo("1|0|0"), "the declared key is back");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] = '{r.Token}_FK2'"), Is.EqualTo("0"), "the undeclared one on the product's own table is dropped, as it would be without a rebuild");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("0"));
        });
    }

    // A key the rest of this step drops anyway -- from a table it drops for leaving the package, or one the package does not
    // declare on a table it does -- is not one the rebuild has to put back, so it cannot refuse the rebuild.
    [Test]
    public void AKeyFromATableThisDeployDrops_DoesNotRefuseTheRebuild()
    {
        using var r = Seeded();
        var child = $"{r.Token}_C";
        r.Deploy(r.ParentJson("NVARCHAR(50)", child, $"{r.Token}_FK"), _productName);

        Assert.DoesNotThrow(() => r.Deploy(r.ParentJson("NVARCHAR(60)", idType: "BIGINT"), _productName, dropRemovedTables: true));

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT TYPE_NAME(system_type_id) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{r.Parent}') AND [name] = 'Id'"), Is.EqualTo("bigint"));
            Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{child}')"), Is.Null, "the table that left the package is dropped");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("0"), "and nothing waits to be put back");
        });
    }

    [Test]
    public void AnUndeclaredKeyOnTheProductsOwnTable_DoesNotRefuseARebuildThatChangesTheColumnItReferences()
    {
        using var r = Seeded();
        var child = $"{r.Token}_C";
        r.Deploy(r.ParentJson("NVARCHAR(50)", child, $"{r.Token}_FK"), _productName);
        r.Exec($"ALTER TABLE dbo.[{child}] ADD CONSTRAINT [{r.Token}_FK2] FOREIGN KEY (ParentId) REFERENCES dbo.[{r.Parent}] (Id)");

        Assert.DoesNotThrow(() => r.Deploy(r.ParentJson("NVARCHAR(60)", child, $"{r.Token}_FK", idType: "BIGINT"), _productName));

        Assert.Multiple(() =>
        {
            Assert.That(r.Key($"{r.Token}_FK", "ParentId"), Is.EqualTo("1|0|0"), "the declared key is back");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] = '{r.Token}_FK2'"), Is.EqualTo("0"), "the undeclared one is dropped");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] LIKE '{r.Token}%'"), Is.EqualTo("0"));
        });
    }

    // The identity counter was captured before the rebuild's lock, so a row another session inserted in between was
    // copied across and the shadow then reseeded below it: the next insert collided with that row.
    [Test]
    public void ARowInsertedWhileTheRebuildWaitsForItsLock_DoesNotCollideWithTheNextIdentity()
    {
        using var r = new Run(_connectionString, _mainDb);
        string Json(string valType) => $$"""
[ { "Schema": "[dbo]", "Name": "[{{r.Parent}}]",
    "Columns": [ { "Name": "[Id]", "DataType": "INT IDENTITY(1,1)", "Nullable": false }, { "Name": "[Val]", "DataType": "{{valType}}", "Nullable": true } ],
    "Indexes": [ { "Name": "[PK_{{r.Parent}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] } ]
""";
        r.Deploy(Json("NVARCHAR(50)"), _productName);
        r.Exec($"INSERT INTO dbo.[{r.Parent}] (Val) VALUES ('a'), ('b')");

        using var other = new SqlConnection(_connectionString);
        other.Open();
        other.ChangeDatabase(_mainDb);
        using var hold = other.CreateCommand();
        hold.CommandText = $"BEGIN TRANSACTION; UPDATE dbo.[{r.Parent}] WITH (TABLOCKX) SET Val = Val WHERE Id = 1;";
        hold.ExecuteNonQuery();

        var spid = r.Scalar("SELECT @@SPID");
        var rebuild = Task.Run(() => r.Deploy(Json("NVARCHAR(60)"), _productName));
        using var watch = new SqlConnection(_connectionString);
        watch.Open();
        using var w = watch.CreateCommand();
        w.CommandText = $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {spid} AND blocking_session_id = {other.ServerProcessId}";
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while ((int)w.ExecuteScalar()! == 0)
        {
            Assert.That(rebuild.IsCompleted, Is.False, "the rebuild should wait for the other session's lock");
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the rebuild never reached the lock");
            Thread.Sleep(50);
        }

        hold.CommandText = $"INSERT INTO dbo.[{r.Parent}] (Val) VALUES ('c'); COMMIT;";
        hold.ExecuteNonQuery();
        rebuild.Wait(TimeSpan.FromSeconds(120));

        Assert.That(() => r.Exec($"INSERT INTO dbo.[{r.Parent}] (Val) VALUES ('d')"), Throws.Nothing,
            "the counter carried across is the one the table had once it was locked");
        Assert.That(r.Scalar($"SELECT COUNT(*) FROM dbo.[{r.Parent}]"), Is.EqualTo("4"));
    }

    // ---- placement and compression ---------------------------------------------------------------------------------
    //
    // The shadow was created with no clauses, so a rebuilt table landed on the default filegroup, uncompressed. A declared
    // placement then failed every later deploy's "declared but deployed elsewhere" check, an undeclared one moved without a
    // word, and a declared compression was paid for twice.

    private const string FileGroupA = "FG_SchemaSmithTestA";
    private const string FileGroupB = "FG_SchemaSmithTestB";

    [OneTimeSetUp]
    public void EnsureFileGroupsExist()
    {
        using var r = new Run(_connectionString, _mainDb);
        foreach (var fg in new[] { FileGroupA, FileGroupB })
            r.Exec($@"
IF NOT EXISTS (SELECT 1 FROM sys.filegroups WHERE [name] = '{fg}')
BEGIN
  DECLARE @v_Path NVARCHAR(500) = (SELECT LEFT(physical_name, LEN(physical_name) - CHARINDEX('\', REVERSE(physical_name)) + 1) FROM sys.master_files WHERE database_id = DB_ID('{_mainDb}') AND file_id = 1);
  ALTER DATABASE [{_mainDb}] ADD FILEGROUP [{fg}];
  EXEC('ALTER DATABASE [{_mainDb}] ADD FILE (NAME = ''{fg}_1'', FILENAME = ''' + @v_Path + '{fg}_1.ndf'') TO FILEGROUP [{fg}]');
END");
    }

    private static string PlacedJson(string table, string valType, string tableClauses = "", string indexClauses = "") => $$"""
[ { "Schema": "[dbo]", "Name": "[{{table}}]"{{tableClauses}},
    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Val]", "DataType": "{{valType}}", "Nullable": true } ],
    "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": false, "IndexColumns": "[Id]"{{indexClauses}} } ] } ]
""";

    private static string DataSpace(Run r, string table, int indexId = 0) => r.Scalar(
        $"SELECT ds.[name] FROM sys.indexes i JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id WHERE i.[object_id] = OBJECT_ID('dbo.{table}') AND i.index_id = {indexId}");

    [Test]
    public void ADeclaredFileGroup_IsWhereTheRebuiltTableLands_AndTheNextDeploySucceeds()
    {
        using var r = new Run(_connectionString, _mainDb);
        var json = (string valType) => PlacedJson(r.Parent, valType, $", \"FileGroup\": \"[{FileGroupA}]\"", $", \"FileGroup\": \"[{FileGroupA}]\"");
        r.Deploy(json("NVARCHAR(50)"), _productName);
        var before = r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')");

        r.Deploy(json("NVARCHAR(60)"), _productName);

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.Not.EqualTo(before), "setup: the table was rebuilt");
            Assert.That(DataSpace(r, r.Parent), Is.EqualTo(FileGroupA), "the rebuilt heap is on its declared filegroup");
            Assert.That(() => r.Deploy(json("NVARCHAR(60)"), _productName), Throws.Nothing, "and the next deploy finds it there");
        });
    }

    [Test]
    public void AnUndeclaredPlacement_StaysWhereItWas()
    {
        using var r = new Run(_connectionString, _mainDb);
        r.Exec($"CREATE TABLE dbo.[{r.Parent}] (Id INT NOT NULL CONSTRAINT [PK_{r.Parent}] PRIMARY KEY NONCLUSTERED ON [{FileGroupB}], Val NVARCHAR(50) NULL) ON [{FileGroupB}]");
        r.Deploy(PlacedJson(r.Parent, "NVARCHAR(50)"), _productName);
        var before = r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')");

        r.Deploy(PlacedJson(r.Parent, "NVARCHAR(60)"), _productName);

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.Not.EqualTo(before), "setup: the table was rebuilt");
            Assert.That(DataSpace(r, r.Parent), Is.EqualTo(FileGroupB), "a placement the package leaves unmanaged is not the rebuild's to change");
        });
    }

    [Test]
    public void AnIndexOnAnotherFileGroupWithNoDeclaredFileGroup_RefusesTheRebuildByName()
    {
        using var r = new Run(_connectionString, _mainDb);
        r.Exec($"CREATE TABLE dbo.[{r.Parent}] (Id INT NOT NULL, Val NVARCHAR(50) NULL); " +
               $"ALTER TABLE dbo.[{r.Parent}] ADD CONSTRAINT [PK_{r.Parent}] PRIMARY KEY NONCLUSTERED (Id) ON [{FileGroupB}]");
        r.Deploy(PlacedJson(r.Parent, "NVARCHAR(50)"), _productName);
        var before = r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')");

        var ex = Assert.Catch(() => r.Deploy(PlacedJson(r.Parent, "NVARCHAR(60)"), _productName));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"PK_{r.Parent}").And.Contain(FileGroupB).And.Contain("does not declare its FileGroup"));
            Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(DataSpace(r, r.Parent, 2), Is.EqualTo(FileGroupB), "and the index is where it was");
        });
    }

    [Test]
    public void AHeapDeclaredCompressed_IsWrittenOnce()
    {
        using var r = new Run(_connectionString, _mainDb);
        var json = (string valType) => PlacedJson(r.Parent, valType, ", \"CompressionType\": \"PAGE\"");
        r.Deploy(json("NVARCHAR(50)"), _productName);
        r.Exec($"INSERT INTO dbo.[{r.Parent}] (Id, Val) VALUES (1, 'a')");
        var messages = new System.Collections.Generic.List<string>();
        r.Conn.InfoMessage += (_, e) => messages.Add(e.Message);

        r.Deploy(json("NVARCHAR(60)"), _productName);

        Assert.Multiple(() =>
        {
            Assert.That(messages, Has.Some.Contains($"Rebuilding table [dbo].[{r.Parent}]"), "setup: the table was rebuilt");
            Assert.That(r.Scalar($"SELECT data_compression_desc FROM sys.partitions WHERE [object_id] = OBJECT_ID('dbo.{r.Parent}') AND index_id = 0"), Is.EqualTo("PAGE"));
            Assert.That(messages, Has.None.Contains("Altering table compression"), "the shadow was created compressed, so nothing rewrites it again");
        });
    }

    [Test]
    public void ADeclaredFileStreamColumn_RefusesTheRebuild_BeforeAnythingChanges()
    {
        using var r = Seeded();
        r.Parse($$"""
[ { "Schema": "[dbo]", "Name": "[{{r.Parent}}]",
    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Val]", "DataType": "NVARCHAR(50)", "Nullable": true },
                 { "Name": "[Doc]", "DataType": "VARBINARY(MAX)", "Nullable": true, "FileStream": true } ] } ]
""");
        var before = r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')");

        var ex = Assert.Catch(() => r.Exec($"EXEC SchemaSmith.RebuildTable @p_Schema = 'dbo', @p_Table = '{r.Parent}'"));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain("FILESTREAM column"));
            Assert.That(r.Scalar($"SELECT OBJECT_ID('dbo.{r.Parent}')"), Is.EqualTo(before));
        });
    }
}
