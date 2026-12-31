// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A script that leaves a transaction open: what runs after it ran inside that transaction, and the server rolled all of it
/// back when the deploy's session closed, with exit code 0; a step on another session waited for the deploy's own lock.
/// </summary>
[NonParallelizable]
public abstract class OpenTransactionSharedTests : ObjectScriptDeployFixture
{
    protected sealed override string ProductName => "OpenTransactionProduct";

    private const string Folders = """
        { "FolderPath": "Objects", "QuenchSlot": "Objects" },
        { "FolderPath": "Before Scripts", "QuenchSlot": "Before" },
        { "FolderPath": "After Scripts", "QuenchSlot": "After" }
        """;

    private static readonly Dictionary<string, string> TimeBound = new() { ["Target:LockTimeoutSeconds"] = "20" };

    private string Begin => Platform.GetBasePlatform() switch { Platform.SqlServer => "BEGIN TRANSACTION;", Platform.PostgreSQL => "BEGIN;", _ => "START TRANSACTION;" };

    private string Next => Platform.GetBasePlatform() == Platform.SqlServer ? "\nGO\n" : "\n";

    private string Skip => Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "RAISERROR('SCHEMASMITH: SHOULD NOT APPLY', 16, 1);",
        Platform.PostgreSQL => "DO $$ BEGIN RAISE EXCEPTION 'SCHEMASMITH: SHOULD NOT APPLY'; END $$;",
        _ => "SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'SCHEMASMITH: SHOULD NOT APPLY';"
    };

    private string Tracking => Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "[SchemaSmith].[CompletedMigrationScripts] WHERE [ProductName]",
        Platform.PostgreSQL => "\"SchemaSmith\".\"CompletedMigrationScripts\" WHERE \"ProductName\"",
        _ => "`SchemaSmith_CompletedMigrationScripts` WHERE `ProductName`"
    } + $" = '{ProductName}'";

    private static string Row(string step) => $"INSERT INTO otx_log (step) VALUES ('{step}');";

    private string Steps() => string.Join(",", new[] { "first", "second", "third" }.SelectMany(s => Enumerable.Repeat(s, (int)Count($"SELECT COUNT(*) FROM otx_log WHERE step = '{s}'"))));

    [SetUp]
    public void Prepare()
    {
        CleanUp();
        Exec("CREATE TABLE otx_log (step VARCHAR(40) NOT NULL)");
        WritePackage(Folders, "Objects", "Before Scripts", "After Scripts");
    }

    [TearDown]
    public void CleanUp()
    {
        Exec($"DELETE FROM {Tracking}");
        foreach (var table in new[] { "otx_log", "otx_later", "otx_declared" }) Exec($"DROP TABLE IF EXISTS {table}");
    }

    [Test]
    public void AScriptThatSkipsItself_LosesItsOwnTransaction_AndNoOtherScriptsWork()
    {
        WriteFile("Before Scripts", "01_skip.sql", $"{Begin}{Next}{Row("first")}{Next}{Skip}");
        WriteFile("Before Scripts", "02_second.sql", Row("second"));
        WriteFile("After Scripts", "03_third.sql", Row("third"));

        var run = Deploy(settings: TimeBound);
        var log = Lines(run);
        var steps = Steps();
        var recorded = Count($"SELECT COUNT(*) FROM {Tracking}");
        Deploy(settings: TimeBound);

        Assert.Multiple(() =>
        {
            Assert.That(steps, Is.EqualTo("second,third"), log);
            Assert.That(recorded, Is.EqualTo(3), "each is recorded, the skipped one too");
            Assert.That(run.Log, Has.Some.Match(@"^\[.*\] +Rolled back the transaction that .*01_skip\.sql left open$"), log);
            Assert.That(Steps(), Is.EqualTo("second,third"), "the next deploy runs none of them again");
        });
    }

    // On SQL Server and PostgreSQL a declared index is made on another session, which waited for the table without end.
    [Test]
    public void AfterASkippedScript_ALaterStepOnTheTableItWrote_DoesNotWaitForIt()
    {
        DeployedTable(withIndex: false);
        WriteFile("Before Scripts", "01_skip.sql", $"{Begin}{Next}INSERT INTO otx_declared (id) VALUES (1);{Next}{Skip}");
        WriteTable(withIndex: true);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var run = Deploy(settings: TimeBound);

        Assert.Multiple(() =>
        {
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(15)), Lines(run));
            Assert.That(Count("SELECT COUNT(*) FROM otx_declared"), Is.Zero, "the skipped script's row is not stored");
        });
    }

    // Object scripts that fail are run again when the others have run. The transaction of the first attempt was still open.
    [Test]
    public void AnObjectScriptThatFailsAndThenApplies_IsStoredOnce_AndSoIsTheWorkOfTheOthers()
    {
        WriteFile("Objects", "01_first.sql", $"{Begin}{Next}{Row("first")}{Next}INSERT INTO otx_later (id) VALUES (1);{Next}COMMIT;");
        WriteFile("Objects", "02_later.sql", "CREATE TABLE otx_later (id INT NOT NULL);");
        WriteFile("After Scripts", "03_third.sql", Row("third"));

        var run = Deploy(settings: TimeBound);

        Assert.Multiple(() =>
        {
            Assert.That(Steps(), Is.EqualTo("first,third"), Lines(run));
            Assert.That(Count("SELECT COUNT(*) FROM otx_later"), Is.EqualTo(1));
        });
    }

    [Test]
    public void AForgottenCommit_FailsTheDeploy_NamingTheScript_AndAResumedRunRunsAllOfItAgain()
    {
        var checkpoints = Path.Join(Path.GetTempPath(), $"Checkpoint_{Guid.NewGuid():N}");
        try
        {
            WriteFile("Before Scripts", "01_first.sql", $"{Begin}{Next}{Row("first")}");
            WriteFile("Before Scripts", "02_second.sql", Row("second"));
            WriteFile("After Scripts", "03_third.sql", Row("third"));

            var run = Deploy(expectSuccess: false, checkpointDir: checkpoints, settings: TimeBound);
            var log = Lines(run);
            var steps = Steps();
            WriteFile("Before Scripts", "01_first.sql", $"{Begin}{Next}{Row("first")}{Next}COMMIT;");
            Deploy(checkpointDir: checkpoints, resume: true, settings: TimeBound);

            Assert.Multiple(() =>
            {
                Assert.That(steps, Is.Empty, "setup: it was rolled back");
                Assert.That(run.Failure?.Error, Does.Contain("01_first.sql left a transaction open").And.Contain("02_second.sql").And.Not.Contain("03_third.sql"), log);
                Assert.That(Steps(), Is.EqualTo("first,second,third"), "the resumed run took nothing for done that was rolled back");
            });
        }
        finally
        {
            if (Directory.Exists(checkpoints)) Directory.Delete(checkpoints, true);
        }
    }

    [Test]
    public void AForgottenCommit_IsRefusedBeforeALaterStepWaitsForItsTable()
    {
        DeployedTable(withIndex: false);
        WriteFile("Before Scripts", "01_first.sql", $"{Begin}{Next}INSERT INTO otx_declared (id) VALUES (1);");
        WriteTable(withIndex: true);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var run = Deploy(expectSuccess: false, settings: TimeBound);

        Assert.Multiple(() =>
        {
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(15)), Lines(run));
            Assert.That(run.Failure?.Error, Does.Contain("01_first.sql left a transaction open"), Lines(run));
            Assert.That(Count("SELECT COUNT(*) FROM otx_declared"), Is.Zero);
        });
    }

    [Test]
    public void ATransactionOpenedInOneScript_AndCommittedInALaterOneOfTheSlot_IsStored()
    {
        WriteFile("Before Scripts", "01_first.sql", $"{Begin}{Next}{Row("first")}");
        WriteFile("Before Scripts", "02_second.sql", Row("second"));
        WriteFile("Before Scripts", "03_commit.sql", "COMMIT;");

        var run = Deploy(settings: TimeBound);

        Assert.That(Steps(), Is.EqualTo("first,second"), Lines(run));
    }

    // SQL Server fails the script itself, because the EXEC left a transaction open. No PostgreSQL routine can.
    [Test]
    public void ATransactionAProcedureOpened_IsTheOneOfTheScriptThatCalledIt()
    {
        if (Platform.GetBasePlatform() == Platform.PostgreSQL) Assert.Ignore("No routine opens a transaction that outlives it on PostgreSQL.");
        var sqlServer = Platform.GetBasePlatform() == Platform.SqlServer;
        Exec(sqlServer ? $"CREATE PROCEDURE otx_opens AS BEGIN {Begin} {Row("first")} END" : $"CREATE PROCEDURE otx_opens() BEGIN {Begin} {Row("first")} END");
        try
        {
            WriteFile("Before Scripts", "01_calls.sql", sqlServer ? "EXEC otx_opens;" : "CALL otx_opens();");
            WriteFile("Before Scripts", "02_second.sql", Row("second"));

            var run = Deploy(expectSuccess: false, settings: TimeBound);

            Assert.Multiple(() =>
            {
                Assert.That(run.Failure?.Error, Does.Contain(sqlServer ? "Transaction count after EXECUTE" : "01_calls.sql left a transaction open"), Lines(run));
                Assert.That(Count("SELECT COUNT(*) FROM otx_log WHERE step = 'first'"), Is.Zero, "nothing the procedure did is stored");
            });
        }
        finally
        {
            Exec("DROP PROCEDURE otx_opens");
        }
    }

    // The transaction is the first script's, so it is not the second one's to end.
    [Test]
    public void AScriptThatFailsInAnEarlierScriptsTransaction_NamesBoth()
    {
        WriteFile("Before Scripts", "01_first.sql", $"{Begin}{Next}{Row("first")}");
        WriteFile("Before Scripts", "02_broken.sql", "INSERT INTO otx_no_such_table (step) VALUES ('x');");
        WriteFile("Before Scripts", "03_third.sql", Row("third"));

        var run = Deploy(expectSuccess: false, settings: TimeBound);

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Some.Contains("01_first.sql left a transaction open").And.Some.Contains("otx_no_such_table"), Lines(run));
            Assert.That(Steps(), Is.Empty);
        });
    }

    private void DeployedTable(bool withIndex)
    {
        WriteTable(withIndex);
        Deploy(settings: TimeBound);
    }

    private void WriteTable(bool withIndex)
    {
        var schema = Platform.GetBasePlatform() switch { Platform.SqlServer => "\"Schema\": \"dbo\", ", Platform.PostgreSQL => "\"Schema\": \"public\", ", _ => "" };
        WriteFile("Tables", "otx_declared.json", $$"""
            { {{schema}}"Name": "otx_declared", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ]{{(withIndex ? """, "Indexes": [ { "Name": "ix_otx_declared", "IndexColumns": "id" } ]""" : "")}} }
            """);
    }

    private static string Lines(DeployResult run) => string.Join("\n", run.Log.Prepend(run.Failure?.Error));
}
