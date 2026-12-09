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
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`wtr_t`");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`wtr_new`");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ProductName = '{ProductName}'");
    }

    private const string TableAccount = "ss_table_rights", TableAccountPassword = "Table-Rights-2026x";

    // Every right the table work needs, granted table by table on the tables it writes, less the one named.
    private void AnAccountWithout(string table, string right)
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        Exec($"DROP USER IF EXISTS '{TableAccount}'@'%'");
        Exec($"CREATE USER '{TableAccount}'@'%' IDENTIFIED BY '{TableAccountPassword}'");
        Exec($"GRANT SELECT, CREATE, ALTER, DROP, INDEX, REFERENCES, EXECUTE, CREATE ROUTINE, ALTER ROUTINE, CREATE TEMPORARY TABLES, LOCK TABLES, CREATE VIEW, SHOW VIEW, TRIGGER, EVENT ON `{MainDb}`.* TO '{TableAccount}'@'%'");
        var tables = Convert.ToString(Scalar($"SELECT GROUP_CONCAT(TABLE_NAME) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME LIKE 'SchemaSmith\\_%'"))!
            .Split(',', StringSplitOptions.RemoveEmptyEntries).Append("wtr_t");
        foreach (var t in tables)
        {
            var rights = new[] { "INSERT", "UPDATE", "DELETE" }.Where(r => !(t == table && r == right)).ToList();
            Exec($"GRANT {string.Join(", ", rights)} ON `{MainDb}`.`{t}` TO '{TableAccount}'@'%'");
        }
        WriteFile("Tables", "wtr_new.json", """{ "Name": "`wtr_new`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false} ] }""");
    }

    private bool NoteAdded => Count($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'wtr_t' AND COLUMN_NAME = 'note'") > 0;
    private bool NewTableCreated => Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'wtr_new'") > 0;

    [TestCase("SchemaSmith_ProductOwnership", "INSERT")]
    [TestCase("SchemaSmith_ProductOwnership", "UPDATE")]
    [TestCase("SchemaSmith_ProductOwnership", "DELETE")]
    [TestCase("SchemaSmith_ChangeAudit", "INSERT")]
    [TestCase("SchemaSmith_StatusMessages", "INSERT")]
    public void AnAccountThatMayNotWriteASchemaSmithTable_IsRefusedBeforeAnyChange_NamingTheGrant(string table, string right)
    {
        AnAccountWithout(table, right);

        var result = Deploy(expectSuccess: false, login: (TableAccount, TableAccountPassword));

        var error = result.Failure?.Error ?? "(the deploy did not stop)";
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain($"Grant this account {(table == "SchemaSmith_ProductOwnership" ? "INSERT, UPDATE and DELETE" : "INSERT")} on {MainDb}.{table}"),
                "the stop does not name the grant");
            Assert.That(error, Does.Contain("denied"), "the engine's own words are not kept");
            Assert.That(NoteAdded, Is.False, "the column was added before the refusal");
            Assert.That(NewTableCreated, Is.False, "the new table was created before the refusal");
        });
    }

    [Test]
    public void APreviewByAnAccountThatMayNotWriteOwnership_StillRuns()
    {
        AnAccountWithout("SchemaSmith_ProductOwnership", "INSERT");

        var result = Deploy(whatIf: true, expectSuccess: false, login: (TableAccount, TableAccountPassword));

        Assert.That(result.Failure?.Error, Is.Null, "a preview changes nothing, so it needs no right to write the ownership table");
    }

    [Test]
    public void AnAccountWithTheTableRights_Deploys()
    {
        AnAccountWithout("", "");

        Deploy(login: (TableAccount, TableAccountPassword));

        Assert.Multiple(() =>
        {
            Assert.That(NoteAdded, Is.True, "the column was not added");
            Assert.That(NewTableCreated, Is.True, "the new table was not created");
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ProductName = '{ProductName}' AND ObjectName IN ('wtr_new', '`wtr_new`')"),
                Is.EqualTo(1), "the new table is not owned");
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
