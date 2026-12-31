// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

// MySQL and MariaDB keep no "not trusted" mark on a foreign key. One that a deploy puts back over rows it would refuse looks
// like any other, so the deploy records it, and later deploys look at the rows until they are corrected or accepted.
public abstract class ForeignKeyOverBreakingRowsSharedTests : ObjectScriptDeployFixture
{
    private const string Parent = "fbr_parent", Child = "fbr_child", Key = "fk_fbr_child_parent";
    private const string OrphanInsert = $"INSERT INTO `{Child}` (id, parent_id) VALUES (50, 99);";

    private string Record => $"`{MainDb}`.SchemaSmith_RebuildSetAsideForeignKeys";

    [SetUp]
    [TearDown]
    public void DropTables() => TransientRetry.Run(() =>
    {
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Child}`");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Parent}`");
        Exec($"DELETE FROM {Record} WHERE ChildTable = '{Child}'");
        // A table recorded for this product and absent from its package would be dropped by the test that makes its own.
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ProductName = '{ProductName}'");
    });

    // The key comes off for the parent's type change, or for the parent's rebuild.
    private void WriteTables(bool changed, bool rebuild)
    {
        var id = changed && !rebuild ? "BIGINT" : "INT";
        WriteFile("Tables", "parent.json", $$"""
            { "Name": "{{Parent}}", {{(rebuild ? "\"RebuildPolicy\": { \"Mode\": \"ALWAYS\" }," : "")}}
              "Columns": [ { "Name": "id", "DataType": "{{id}}", "Nullable": false }, { "Name": "note", "DataType": "{{(changed ? "BIGINT" : "INT")}}", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        WriteFile("Tables", "child.json", $$"""
            { "Name": "{{Child}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "parent_id", "DataType": "{{id}}", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "{{Key}}", "Columns": "parent_id", "RelatedTable": "{{Parent}}", "RelatedColumns": "id" } ] }
            """);
    }

    private void SlotRuns(string script) => WriteFile("Between", "010_slot[ALWAYS].sql", script);

    private DeployResult DeployThatLetsAnOrphanIn(bool rebuild, bool scriptFails)
    {
        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteTables(changed: false, rebuild);
        SlotRuns("SELECT 1;");
        Deploy();
        Exec($"INSERT INTO `{MainDb}`.`{Parent}` (id) VALUES (1)");
        Exec($"INSERT INTO `{MainDb}`.`{Child}` (id, parent_id) VALUES (1, 1), (2, NULL)");
        WriteTables(changed: true, rebuild);
        SlotRuns(OrphanInsert + (scriptFails ? "\nSELECT * FROM fbr_no_such_table;" : ""));
        var run = Deploy(expectSuccess: false);
        SlotRuns("SELECT 1;");
        Assert.That(Orphans(), Is.EqualTo(1), "setup: the row went in while the key was off: " + Log(run));
        Assert.That(KeyCount(), Is.EqualTo(1), "setup: the key is back: " + Log(run));
        return run;
    }

    private long Orphans() => Count($"SELECT COUNT(*) FROM `{MainDb}`.`{Child}` WHERE parent_id = 99");
    private long Recorded() => Count($"SELECT COUNT(*) FROM {Record} WHERE ChildTable = '{Child}'");
    private long KeyCount() => Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Child}' AND CONSTRAINT_NAME = '{Key}'");
    private static string Log(DeployResult run) => run.Failure?.Error + " | " + string.Join(" | ", run.Log);
    private static string Match(DeployResult run, string pattern) => run.Log.Select(l => Regex.Match(l, pattern)).FirstOrDefault(m => m.Success)?.Groups[1].Value ?? "";

    [Test]
    public void AKeyPutBackOverARowThatBreaksIt_FailsEveryDeploy_UntilTheRowIsCorrected([Values] bool rebuild, [Values] bool scriptFails)
    {
        var first = DeployThatLetsAnOrphanIn(rebuild, scriptFails);
        var preview = Deploy(whatIf: true);
        var second = Deploy(expectSuccess: false);
        var third = Deploy(expectSuccess: false);
        Exec($"DELETE FROM `{MainDb}`.`{Child}` WHERE id = 50");
        var corrected = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(first.Log, Has.Some.Match($"^WARN .*{Child}.*{Key}.*rows.*no matching row"), Log(first));
            Assert.That(preview.Log, Has.Some.Match($"^WARN .*would fail.*{Child}.*{Key}"), Log(preview));
            foreach (var run in new[] { second, third })
            {
                Assert.That(run.Failure?.Error, Does.Contain($"Stored rows break foreign key {Key}. See the deploy log."), Log(run));
                Assert.That(run.Log, Has.Some.Contains($"{Child}.{Key}").And.Some.Contains("DELETE FROM"), Log(run));
            }
            Assert.That(corrected.Failure, Is.Null, Log(corrected));
            Assert.That(KeyCount(), Is.EqualTo(1));
            Assert.That(Recorded(), Is.Zero, "nothing stays recorded");
        });
    }

    [Test]
    public void TheMessage_GivesTheQueryThatFindsTheRows_AndTheStatementThatAcceptsThem()
    {
        DeployThatLetsAnOrphanIn(rebuild: false, scriptFails: false);

        var run = Deploy(expectSuccess: false);
        var query = Match(run, "To find them: (SELECT .*?);");
        var accept = Match(run, "To accept them: (DELETE .*?);");

        Assert.That(query, Is.Not.Empty, Log(run));
        Assert.That(accept, Is.Not.Empty, Log(run));
        Assert.That(Scalar(query), Is.EqualTo(50), "the row's id");
        Exec(accept);
        var accepted = Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(accepted.Failure, Is.Null, Log(accepted));
            Assert.That(accepted.Log, Has.None.Contains(Key), Log(accepted));
            Assert.That(Orphans(), Is.EqualTo(1), "the row stays");
        });
    }

    // Another application's table, referencing a table that a deploy rebuilds.
    [Test]
    public void AKeyOfATableOutsideThePackage_IsNamedInAWarningEveryTime_AndFailsNothing()
    {
        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteTables(changed: false, rebuild: true);
        File.Delete(Path.Join(TemplateDir, "Tables", "child.json"));
        SlotRuns("SELECT 1;");
        Deploy();
        Exec($"CREATE TABLE `{MainDb}`.`{Child}` (id INT NOT NULL PRIMARY KEY, parent_id INT NULL, CONSTRAINT `{Key}` FOREIGN KEY (parent_id) REFERENCES `{MainDb}`.`{Parent}` (id))");
        WriteTables(changed: true, rebuild: true);
        File.Delete(Path.Join(TemplateDir, "Tables", "child.json"));
        SlotRuns(OrphanInsert);

        var first = Deploy();
        SlotRuns("SELECT 1;");
        var second = Deploy();
        var preview = Deploy(whatIf: true);
        Assert.That(KeyCount(), Is.EqualTo(1), Log(second));
        Exec($"ALTER TABLE `{MainDb}`.`{Child}` DROP FOREIGN KEY `{Key}`");
        var afterADrop = Deploy();

        Assert.Multiple(() =>
        {
            foreach (var run in new[] { first, second, preview })
                Assert.That(run.Log, Has.Some.Match($"^WARN .*{Child}.*{Key}.*rows.*no matching row"), Log(run));
            Assert.That(afterADrop.Log, Has.None.Contains(Key), Log(afterADrop));
            Assert.That(KeyCount(), Is.Zero, "a key someone dropped since is not put back");
            Assert.That(Recorded(), Is.Zero);
        });
    }

    // What a deploy killed while it put the key back leaves: the record marked, the key there or not.
    [Test]
    public void ADeployKilledWhileThePutBackRan_IsFinishedByTheNext([Values] bool keyIsThere)
    {
        DeployThatLetsAnOrphanIn(rebuild: false, scriptFails: false);
        Exec($"UPDATE {Record} SET PutBack = 1 WHERE ChildTable = '{Child}'");
        if (!keyIsThere) Exec($"ALTER TABLE `{MainDb}`.`{Child}` DROP FOREIGN KEY `{Key}`");

        var next = Deploy(expectSuccess: false);
        var then = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(next.Log, Has.Some.Match($"{Child}.{Key} .*rows that have no matching row"), Log(next));
            Assert.That(then.Failure?.Error, Does.Contain($"Stored rows break foreign key {Key}"), Log(then));
            Assert.That(KeyCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public void AnAccountThatCannotReadTheRows_IsNotToldTheyFit()
    {
        const string account = "ss_fbr_noread", password = "No-Read-2026x!";
        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteTables(changed: false, rebuild: false);
        SlotRuns("SELECT 1;");
        Deploy();
        Exec($"DROP USER IF EXISTS '{account}'@'%'");
        Exec($"CREATE USER '{account}'@'%' IDENTIFIED BY '{password}'");
        try
        {
            Exec($"GRANT EXECUTE ON `{MainDb}`.* TO '{account}'@'%'");
            Exec($"GRANT ALTER, REFERENCES ON `{MainDb}`.`{Child}` TO '{account}'@'%'");
            Exec($"GRANT ALTER, REFERENCES ON `{MainDb}`.`{Parent}` TO '{account}'@'%'");
            var limited = new MySqlConnector.MySqlConnectionStringBuilder(MainConnectionString) { UserID = account, Password = password, Database = MainDb, Pooling = false, AllowUserVariables = true };
            using var connection = new MySqlConnector.MySqlConnection(limited.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"CALL SchemaSmith_RowsBreakingForeignKey('{MainDb}', '{Child}', '{Key}', NULL, NULL, NULL, NULL, @found, @query); SELECT CONCAT(@found, ' ', @query)";
            Assert.That(command.ExecuteScalar(), Is.EqualTo($"2 SELECT c.* FROM `{MainDb}`.`{Child}` c WHERE c.`parent_id` IS NOT NULL AND NOT EXISTS (SELECT 1 FROM `{MainDb}`.`{Parent}` p WHERE p.`id` = c.`parent_id`)"));
        }
        finally
        {
            Exec($"DROP USER IF EXISTS '{account}'@'%'");
        }
    }

    // SIGNAL carries 128 characters, and the server's own text for a refused key is longer.
    [Test]
    public void TheErrorOfARefusedKey_NamesIt_AndIsNotCutShort()
    {
        var run = DeployThatLetsAnOrphanIn(rebuild: false, scriptFails: false);

        Assert.That(run.Failure?.Error, Does.Contain($"Foreign key {Key} was refused (error 1452). See the deploy log."), Log(run));
    }

    [Test]
    public void TheRecordSurvivesAForcedReKindle()
    {
        DeployThatLetsAnOrphanIn(rebuild: false, scriptFails: false);

        var run = RunDrift("--ForceReKindle");

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.SummaryJson, Does.Contain($"Stored rows break foreign key {Key}"), run.SummaryJson);
        });
    }
}
