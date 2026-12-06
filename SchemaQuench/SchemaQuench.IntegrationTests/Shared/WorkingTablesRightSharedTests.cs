// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB: SchemaSmith's table work runs in temporary tables. An account without CREATE TEMPORARY TABLES got the
/// engine's bare "Access denied … to database …", which names neither the right nor why. The run now stops before the
/// table work, naming the right, with the engine's words kept.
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
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`wtr_t`");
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
