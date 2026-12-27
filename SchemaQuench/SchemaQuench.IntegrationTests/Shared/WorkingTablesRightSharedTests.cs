// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB: SchemaSmith's table work runs in temporary tables. An account without CREATE TEMPORARY TABLES got the
/// engine's bare "Access denied … to database …", which names neither the right nor why. The run now stops before the
/// table work, naming the right, with the engine's words kept. So, too, an account that may not write the ownership,
/// audit or progress tables: before this check the table changed first and the run failed after.
/// </summary>
[NonParallelizable]
public abstract class WorkingTablesRightSharedTests : ObjectScriptDeployFixture
{
    private const string Account = "ss_no_temp_tables", AccountPassword = "No-Temp-Tables-2026x";

    [SetUp]
    public void AnAccountWithEveryRightButTemporaryTables()
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`wtr_t`");
        WritePackage("");
        WriteFile("Tables", "wtr_t.json", """{ "Name": "`wtr_t`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false} ] }""");
        Deploy();
        Exec($"CREATE USER '{Account}'@'%' IDENTIFIED BY '{AccountPassword}'");
        Exec($"GRANT SELECT, INSERT, UPDATE, DELETE, CREATE, ALTER, DROP, INDEX, REFERENCES, EXECUTE, CREATE ROUTINE, ALTER ROUTINE ON `{MainDb}`.* TO '{Account}'@'%'");
        WriteFile("Tables", "wtr_t.json", """{ "Name": "`wtr_t`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`note`","DataType":"VARCHAR(10)","Nullable":true} ] }""");
    }

    [TearDown]
    public void DropThem()
    {
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
        Exec($"DROP USER IF EXISTS '{TableAccount}'@'%'");
        Exec($"DROP USER IF EXISTS '{TableAccountNoDatabaseSelect}'@'%'");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`wtr_t`");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`wtr_new`");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ProductName = '{ProductName}'");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ExpressionMap WHERE ObjectTable = 'wtr_t'");
    }

    private const string TableAccount = "ss_table_rights", TableAccountPassword = "Table-Rights-2026x";
    // An account given SELECT table by table has its own name: a session keeps the database-level rights it had when it last
    // chose its database, so a pooled session of an account without database-wide SELECT would carry that into a later test.
    private const string TableAccountNoDatabaseSelect = "ss_table_rights_s";
    private string _login = TableAccount;

    // Every right the table work needs, granted table by table on the tables it writes, less the one named. SELECT, when it is
    // the one left out, is granted table by table too, on every table but the one named. UPDATE (ObjectType) leaves the
    // table its UPDATE right on that column alone.
    private void AnAccountWithout(string table, string right)
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        var selectByTable = right == "SELECT";
        _login = selectByTable ? TableAccountNoDatabaseSelect : TableAccount;
        Exec($"DROP USER IF EXISTS '{_login}'@'%'");
        Exec($"CREATE USER '{_login}'@'%' IDENTIFIED BY '{TableAccountPassword}'");
        Exec($"GRANT {(selectByTable ? "" : "SELECT, ")}CREATE, ALTER, DROP, INDEX, REFERENCES, EXECUTE, CREATE ROUTINE, ALTER ROUTINE, CREATE TEMPORARY TABLES, LOCK TABLES, CREATE VIEW, SHOW VIEW, TRIGGER, EVENT ON `{MainDb}`.* TO '{_login}'@'%'");
        var tables = Convert.ToString(Scalar($"SELECT GROUP_CONCAT(TABLE_NAME) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME LIKE 'SchemaSmith\\_%'"))!
            .Split(',', StringSplitOptions.RemoveEmptyEntries).Append("wtr_t");
        foreach (var t in tables)
        {
            // A server that folds names lists schemasmith_productownership for SchemaSmith_ProductOwnership.
            var isTable = string.Equals(t, table, StringComparison.OrdinalIgnoreCase);
            var rights = new[] { "SELECT", "INSERT", "UPDATE", "DELETE" }.Where(r => (r != "SELECT" || selectByTable) && !(isTable && (r == right || right.StartsWith(r + " ", StringComparison.Ordinal)))).ToList();
            if (isTable && right.StartsWith("UPDATE ", StringComparison.Ordinal)) rights.Add($"UPDATE {right[7..]}");
            Exec($"GRANT {string.Join(", ", rights)} ON `{MainDb}`.`{t}` TO '{_login}'@'%'");
        }
        WriteFile("Tables", "wtr_new.json", """{ "Name": "`wtr_new`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false} ] }""");
    }

    private bool NoteAdded => Count($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'wtr_t' AND COLUMN_NAME = 'note'") > 0;
    private bool NewTableCreated => Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'wtr_new'") > 0;

    [TestCase("SchemaSmith_ProductOwnership", "INSERT")]
    [TestCase("SchemaSmith_ProductOwnership", "UPDATE")]
    [TestCase("SchemaSmith_ProductOwnership", "DELETE")]
    [TestCase("SchemaSmith_ChangeAudit", "INSERT")]
    [TestCase("SchemaSmith_ChangeAudit", "DELETE")]
    [TestCase("SchemaSmith_PendingIndexSwaps", "SELECT")]
    [TestCase("SchemaSmith_PendingIndexSwaps", "INSERT")]
    [TestCase("SchemaSmith_PendingIndexSwaps", "DELETE")]
    [TestCase("SchemaSmith_RebuildSetAsideForeignKeys", "SELECT")]
    [TestCase("SchemaSmith_RebuildSetAsideForeignKeys", "INSERT")]
    [TestCase("SchemaSmith_RebuildSetAsideForeignKeys", "DELETE")]
    [TestCase("SchemaSmith_StatusMessages", "INSERT")]
    public void AnAccountThatMayNotWriteASchemaSmithTable_IsRefusedBeforeAnyChange_NamingTheGrant(string table, string right)
    {
        AnAccountWithout(table, right);

        var result = Deploy(expectSuccess: false, login: (_login, TableAccountPassword));

        var error = result.Failure?.Error ?? "(the deploy did not stop)";
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain($"Grant this account {table switch { "SchemaSmith_ProductOwnership" => "SELECT, INSERT, UPDATE and DELETE", "SchemaSmith_ChangeAudit" or "SchemaSmith_PendingIndexSwaps" or "SchemaSmith_RebuildSetAsideForeignKeys" => "SELECT, INSERT and DELETE", _ => "INSERT" }} on {MainDb}.{table}"),
                "the stop does not name the grant");
            Assert.That(error, Does.Contain("denied"), "the engine's own words are not kept");
            Assert.That(NoteAdded, Is.False, "the column was added before the refusal");
            Assert.That(NewTableCreated, Is.False, "the new table was created before the refusal");
        });
    }

    // The run reads the ownership table, so it needs SELECT there, and the refusal names it. An UPDATE right on some columns
    // only is refused by the engine column by column (1143); the stop is worded as any other.
    [TestCase("SELECT")]
    [TestCase("UPDATE (ObjectType)")]
    public void AnAccountThatMayNotReadOrUpdateOwnershipInFull_IsRefusedBeforeAnyChange_NamingTheGrant(string right)
    {
        AnAccountWithout("SchemaSmith_ProductOwnership", right);

        var result = Deploy(expectSuccess: false, login: (_login, TableAccountPassword));

        var error = result.Failure?.Error ?? "(the deploy did not stop)";
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain($"Grant this account SELECT, INSERT, UPDATE and DELETE on {MainDb}.SchemaSmith_ProductOwnership"), "the stop does not name the grant");
            Assert.That(error, Does.Contain(right == "SELECT" ? "SELECT command denied" : "UPDATE command denied"), "the engine's own words are not kept");
            Assert.That(NoteAdded, Is.False, "the column was added before the refusal");
        });
    }

    // The procedures read the change audit during the work (the foreign-key step on every run), so an account that may write
    // it but not read it would fail after the tables changed. It is refused first, naming SELECT.
    [Test]
    public void AnAccountThatMayWriteTheAuditButNotReadIt_IsRefusedBeforeAnyChange_NamingTheGrant()
    {
        AnAccountWithout("SchemaSmith_ChangeAudit", "SELECT");

        var result = Deploy(expectSuccess: false, login: (_login, TableAccountPassword));

        var error = result.Failure?.Error ?? "(the deploy did not stop)";
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain($"Grant this account SELECT, INSERT and DELETE on {MainDb}.SchemaSmith_ChangeAudit"), "the stop does not name the grant");
            Assert.That(error, Does.Contain("SELECT command denied"), "the engine's own words are not kept");
            Assert.That(NoteAdded, Is.False, "the column was added before the refusal");
        });
    }

    [Test]
    public void APreviewByAnAccountThatMayNotWriteOwnership_StillRuns()
    {
        AnAccountWithout("SchemaSmith_ProductOwnership", "INSERT");

        var result = Deploy(whatIf: true, expectSuccess: false, login: (_login, TableAccountPassword));

        Assert.That(result.Failure?.Error, Is.Null, "a preview changes nothing, so it needs no right to write the ownership table");
    }

    [Test]
    public void AnAccountWithTheTableRights_Deploys()
    {
        AnAccountWithout("", "");

        Deploy(login: (_login, TableAccountPassword));

        Assert.Multiple(() =>
        {
            Assert.That(NoteAdded, Is.True, "the column was not added");
            Assert.That(NewTableCreated, Is.True, "the new table was not created");
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ProductName = '{ProductName}' AND ObjectName IN ('wtr_new', '`wtr_new`')"),
                Is.EqualTo(1), "the new table is not owned");
        });
    }

    // The expression map is not among the documented rights: it is a cache, and a run that cannot write it compares text on
    // the next run. Before the table work, a check another tool added (so with no map row), declared in other words than the
    // engine stores, is proved unchanged on a scratch copy and its map row written. An account that may not write the map
    // must then apply the check as before, not fail the deploy before its first change.
    [Test]
    public void AnAccountThatMayNotWriteTheExpressionMap_StillDeploys_AndAppliesACheckItCouldNotRecord()
    {
        if (!TestVersionGates.SupportsCheckConstraints(Platform, MainConnectionString))
            Assert.Ignore("CHECK constraints require MySQL 8.0.16, so no check can be arranged for the map to miss; skipped below the floor.");
        Exec($"ALTER TABLE `{MainDb}`.`wtr_t` ADD CONSTRAINT ck_wtr_id CHECK (`id` > 0)");
        WritePackage("""{ "FolderPath": "Before", "QuenchSlot": "Before" }""", "Before");
        WriteFile("Before", "mark [ALWAYS].sql", "INSERT INTO wtr_t (id) VALUES (7);");
        AnAccountWithout("SchemaSmith_ExpressionMap", "INSERT");
        WriteFile("Tables", "wtr_t.json", """{ "Name": "`wtr_t`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`note`","DataType":"VARCHAR(10)","Nullable":true} ], "CheckConstraints": [ { "Name": "ck_wtr_id", "Expression": "id > 0" } ] }""");

        var result = Deploy(expectSuccess: false, login: (_login, TableAccountPassword));

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Is.Null, "the deploy failed");
            Assert.That(NoteAdded, Is.True, "the column was not added");
            Assert.That(NewTableCreated, Is.True, "the new table was not created");
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.`wtr_t` WHERE id = 7"), Is.EqualTo(1), "the Before script did not run");
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.CHECK_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{MainDb}' AND CONSTRAINT_NAME = 'ck_wtr_id'"),
                Is.EqualTo(1), "the check is not there");
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.SchemaSmith_ExpressionMap WHERE ObjectTable = 'wtr_t' AND ObjectName IN ('ck_wtr_id', '`ck_wtr_id`')"),
                Is.Zero, "the map holds a row the account could not write");
            Assert.That(result.Audit, Has.Some.Matches<ChangeAuditRow>(r => r.ObjectName.Contains("ck_wtr_id", StringComparison.Ordinal)),
                "the check was not applied: " + result.DescribeAudit());
        });
    }

    [Test]
    public void AnAccountThatMayNotCreateTemporaryTables_IsToldWhichRightAndWhy()
    {
        var result = Deploy(expectSuccess: false, login: (Account, AccountPassword));

        var error = result.Failure?.Error ?? "(the deploy did not stop)";
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain("CREATE TEMPORARY TABLES").And.Contain(MainDb), "the stop does not name the right and the database");
            Assert.That(error, Does.Contain("denied"), "the engine's own words are not kept");
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'wtr_t' AND COLUMN_NAME = 'note'"),
                Is.Zero, "the table work ran");
        });
    }
}
