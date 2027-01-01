// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Schema.Configuration;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// H3, through a real deploy: a package that stops declaring a table or a column has the deploy drop it, rows and values
/// with it. Target:DestructiveChangePolicy decides what happens: allow and warn drop it (warn says so), fail refuses the step
/// before anything in it is dropped unless Target:AcceptDestructive names the change. The data must be there after a
/// refusal -- that is the outcome these assert, not the message alone.
/// </summary>
[NonParallelizable]
public abstract class DestructiveChangeSharedTests : ObjectScriptDeployFixture
{
    /// <summary>A table named <paramref name="table"/> with an id key and the given extra columns, all int.</summary>
    protected abstract string TableJson(string table, params string[] columns);
    protected abstract string TableFileName(string table);
    /// <summary>schema.table as the destructive-change list names it.</summary>
    protected abstract string Qualified(string table);
    protected abstract string Insert(string table, string column, int value);
    protected abstract string Drop(string table);
    protected abstract bool ColumnExists(string table, string column);
    protected abstract long SumOf(string table, string column);
    protected abstract long RowCount(string table);

    protected const string Kept = "dc_kept", Gone = "dc_gone";

    [SetUp]
    public void TwoTablesWithData()
    {
        Exec(Drop(Kept));
        Exec(Drop(Gone));
        WritePackage("");
        WriteFile("Tables", TableFileName(Kept), TableJson(Kept, "a", "b"));
        WriteFile("Tables", TableFileName(Gone), TableJson(Gone, "a"));
        Deploy(dropRemovedTables: true);
        Exec(Insert(Kept, "b", 7));
        Exec(Insert(Gone, "a", 9));
    }

    [TearDown]
    public void DropThem()
    {
        Exec(Drop(Kept));
        Exec(Drop(Gone));
    }

    protected void StopDeclaringColumnBAndTableGone()
    {
        WritePackage("");
        WriteFile("Tables", TableFileName(Kept), TableJson(Kept, "a"));
    }

    protected static Dictionary<string, string> Policy(string policy, string accept = null)
    {
        var settings = new Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = policy };
        if (accept != null) settings["Target:AcceptDestructive"] = accept;
        return settings;
    }

    // An in-process caller of the combined TableQuench could not apply the policy: the procedure took no policy and left
    // ModifiedTableQuench at its 'allow' default. Passing nothing must still behave as before.
    [Test]
    public void TheCombinedTableQuench_AppliesThePolicyItIsGiven_AndAllowsWhenGivenNone()
    {
        if (Platform.GetBasePlatform() == Schema.Domain.Platform.MySQL)
            Assert.Ignore("MySQL and MariaDB read the policy from the @schemasmith_destructive_policy session variable, not a parameter.");
        var json = TableJson(Kept, "a").Replace("'", "''");
        string Call(string policy) => Platform == Schema.Domain.Platform.SqlServer
            ? $"EXEC SchemaSmith.TableQuench @ProductName = N'{ProductName}', @TableDefinitions = N'{json}'{(policy == null ? "" : $", @DestructiveChangePolicy = '{policy}'")}"
            : $"CALL \"SchemaSmith\".\"TableQuench\"(p_ProductName := '{ProductName}', p_TableDefinitions := '{json}'{(policy == null ? "" : $", p_DestructiveChangePolicy := '{policy}'")})";

        var refused = Assert.Catch(() => Exec(Call("fail")));
        Assert.Multiple(() =>
        {
            Assert.That(refused?.Message, Does.Contain("Destructive change refused").And.Contain(".b"));
            Assert.That(ColumnExists(Kept, "b"), Is.True, "the refused column is still there");
        });

        Exec(Call(null));
        Assert.That(ColumnExists(Kept, "b"), Is.False, "with no policy given the procedure allows the drop, as before");
    }

    [Test]
    public void UnderFail_TheStepIsRefusedAndTheTableAndColumnKeepTheirData()
    {
        StopDeclaringColumnBAndTableGone();
        var result = Deploy(expectSuccess: false, dropRemovedTables: true, settings: Policy("fail"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Does.Contain("Destructive change refused").And.Contain(Qualified(Kept) + ".b").And.Contain(Qualified(Gone)));
            Assert.That(ColumnExists(Kept, "b"), Is.True, "the column is still there");
            Assert.That(SumOf(Kept, "b"), Is.EqualTo(7), "with its values");
            Assert.That(RowCount(Gone), Is.EqualTo(1), "the removed table is still there, with its row");
            Assert.That(result.Audit.Where(r => r.Action == "destructive").Select(r => r.Mode).Distinct(), Is.EqualTo(new[] { "refused" }));
        });
    }

    [Test]
    public void UnderFail_AnAcceptedChangeGoesAheadAndAnUnnamedOneIsStillRefused()
    {
        StopDeclaringColumnBAndTableGone();
        var result = Deploy(expectSuccess: false, dropRemovedTables: true, settings: Policy("fail", $"{Qualified(Kept)}.b"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Does.Contain(Qualified(Gone)).And.Not.Contain(Qualified(Kept) + ".b"), "the table was not accepted");
            Assert.That(ColumnExists(Kept, "b"), Is.True, "nothing in the refused step was dropped, the accepted column included");
            Assert.That(result.Audit.Where(r => r.Action == "destructive").Select(r => $"{r.ObjectName} {r.Mode}"),
                Is.EquivalentTo(new[] { $"{Qualified(Kept)}.b notApplied", $"{Qualified(Gone)} refused" }), "and the summary does not say the accepted one was made");
            Assert.That(result.Log, Has.None.Contains("Destructive change (accepted)"), "nor does the log");
        });

        var accepted = Deploy(dropRemovedTables: true, settings: Policy("fail", $"{Qualified(Kept)}.b; {Qualified(Gone)}"));
        Assert.Multiple(() =>
        {
            Assert.That(ColumnExists(Kept, "b"), Is.False, "the accepted column was dropped");
            Assert.That(accepted.Audit.Where(r => r.Action == "destructive").Select(r => r.Mode).Distinct(), Is.EqualTo(new[] { "accepted" }));
        });
    }

    /// <summary>False on a server that has no check constraints.</summary>
    protected virtual bool HasChecks => true;
    /// <summary>A statement that makes the statistics object dc_st over column b. Null where there is none.</summary>
    protected virtual string MakeStatistics => null;

    // Whoever accepts the column accepts the loss of these too, and nothing puts one back.
    [Test]
    public void UnderFail_WhatTheColumnTakesAlong_IsNamed_WhenThePackageDoesNotDeclareIt()
    {
        const string child = "dc_child";
        Exec($"CREATE UNIQUE INDEX dc_ux ON {Qualified(Kept)} (b)");
        Exec($"CREATE INDEX dc_two ON {Qualified(Kept)} (a, b)");
        Exec($"CREATE INDEX dc_other ON {Qualified(Kept)} (a)");
        if (MakeStatistics != null) Exec(MakeStatistics);
        if (HasChecks) Exec($"ALTER TABLE {Qualified(Kept)} ADD CONSTRAINT dc_ck CHECK (b > 0)");
        Exec($"CREATE TABLE {Qualified(child)} (r INT, CONSTRAINT dc_fk FOREIGN KEY (r) REFERENCES {Qualified(Kept)} (b))");
        try
        {
            WritePackage("");
            WriteFile("Tables", TableFileName(Kept), TableJson(Kept, "a"));
            WriteFile("Tables", TableFileName(Gone), TableJson(Gone, "a"));
            var expected = (HasChecks ? $"check constraint {Qualified(Kept)}.dc_ck, " : "")
                           + $"foreign key {Qualified(child)}.dc_fk, index {Qualified(Kept)}.dc_two, index {Qualified(Kept)}.dc_ux"
                           + (MakeStatistics == null ? "" : $", statistics {Qualified(Kept)}.dc_st");

            var preview = Deploy(whatIf: true, expectSuccess: false, settings: Policy("fail"));
            var refused = Deploy(expectSuccess: false, settings: Policy("fail"));
            var still = ColumnExists(Kept, "b");
            var accepted = Deploy(settings: Policy("fail", $"{Qualified(Kept)}.b"));

            Assert.Multiple(() =>
            {
                foreach (var run in new[] { preview, refused, accepted })
                    Assert.That(run.Audit.Where(r => r.Action == "destructive").Select(r => r.Detail), Is.EqualTo(new[] { expected }), run.DescribeAudit());
                Assert.That(refused.Failure?.Error, Does.Contain($"column {Qualified(Kept)}.b dropped together with {expected}"));
                Assert.That(still, Is.True);
                Assert.That(accepted.Log, Has.Some.Contains($"Destructive change (accepted): column {Qualified(Kept)}.b dropped together with {expected}"));
                Assert.That(ColumnExists(Kept, "b"), Is.False);
            });
        }
        finally { Exec(Drop(child)); }
    }

    [Test]
    public void UnderFail_AnIndexThePackageDeclaresOverOtherColumns_IsNotNamed()
    {
        string Json(string columns, params string[] names) => TableJson(Kept, names).Replace("\"Indexes\": [", $"\"Indexes\": [ {{ \"Name\": \"dc_ix\", \"IndexColumns\": \"{columns}\" }},");
        WritePackage("");
        WriteFile("Tables", TableFileName(Gone), TableJson(Gone, "a"));
        WriteFile("Tables", TableFileName(Kept), Json("a,b", "a", "b"));
        Deploy();
        WriteFile("Tables", TableFileName(Kept), Json("a", "a"));

        var refused = Deploy(expectSuccess: false, settings: Policy("fail"));

        Assert.That(refused.Audit.Where(r => r.Action == "destructive").Select(r => $"{r.ObjectName} {r.Detail}"), Is.EqualTo(new[] { $"{Qualified(Kept)}.b " }), refused.DescribeAudit());
    }

    // PostgreSQL keeps every name apart by case. SQL Server's database decides, and the suite's is case-sensitive.
    [Test]
    public void UnderFail_AColumnAcceptedInAnotherCase_IsAcceptedWhereTheTargetIgnoresCase()
    {
        WritePackage("");
        WriteFile("Tables", TableFileName(Kept), TableJson(Kept, "a"));
        WriteFile("Tables", TableFileName(Gone), TableJson(Gone, "a"));
        var exact = Platform.GetBasePlatform() != Schema.Domain.Platform.MySQL;
        var result = Deploy(expectSuccess: !exact, settings: Policy("fail", $"{Qualified(Kept)}.B"));

        Assert.Multiple(() =>
        {
            Assert.That(ColumnExists(Kept, "b"), Is.EqualTo(exact));
            Assert.That(result.Audit.Where(r => r.Action == "destructive").Select(r => r.Mode), Is.EqualTo(new[] { exact ? "refused" : "accepted" }));
        });
    }

    [Test]
    public void APreviewUnderFail_DoesNotSayAnAcceptedChangeWouldBeMadeInAStepAnotherWouldStop()
    {
        StopDeclaringColumnBAndTableGone();
        var result = Deploy(whatIf: true, expectSuccess: false, dropRemovedTables: true, settings: Policy("fail", $"{Qualified(Kept)}.b"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Audit.Where(r => r.Action == "destructive").Select(r => $"{r.ObjectName} {r.Mode}"),
                Is.EquivalentTo(new[] { $"{Qualified(Kept)}.b wouldNotApply", $"{Qualified(Gone)} wouldRefuse" }));
            Assert.That(result.Log, Has.None.Contains("Destructive change (accepted)"));
        });
    }

    // The audit names every drop the step set out to make, and a statement that fails leaves the rest unmade. An open
    // read of the removed table makes its drop time out.
    [Test]
    public void AStepThatFails_ReportsOnlyTheDropsItMade()
    {
        StopDeclaringColumnBAndTableGone();
        DeployResult result;
        using (var reader = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString))
        {
            reader.Open();
            if (Platform.GetBasePlatform() != Schema.Domain.Platform.MySQL) reader.ChangeDatabase(MainDb);
            using var transaction = reader.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
            using var read = reader.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = $"SELECT COUNT(*) FROM {Qualified(Gone)}";
            read.ExecuteScalar();
            var settings = new Dictionary<string, string>(Policy("warn")) { [SettingsKeys.LockTimeoutSeconds] = "2", [SettingsKeys.ContentionRetryAttempts] = "1" };
            result = Deploy(expectSuccess: false, dropRemovedTables: true, settings: settings);
        }

        var outcomes = result.Audit.Where(r => r.Action == "destructive").ToDictionary(r => r.ObjectName, r => r.Mode);
        var lines = result.Log.Where(l => l?.Contains("Destructive change") == true).ToList();
        var columnIsThere = ColumnExists(Kept, "b");
        Assert.That(RowCount(Gone), Is.EqualTo(1), "the drop of the table failed");
        if (Platform.GetBasePlatform() == Schema.Domain.Platform.PostgreSQL)
        {
            Assert.That(outcomes, Is.Empty, "the step is one transaction");
            Assert.That(columnIsThere, Is.True);
            return;
        }
        Assert.Multiple(() =>
        {
            Assert.That(outcomes, Is.EquivalentTo(new Dictionary<string, string>
            {
                [Qualified(Gone)] = "stillThere",
                [Qualified(Kept) + ".b"] = columnIsThere ? "stillThere" : "warned",
            }));
            Assert.That(lines, Has.None.Contains(Qualified(Gone)), "the log does not say that the table is dropped");
            Assert.That(lines.Count(l => l.Contains($"{Qualified(Kept)}.b dropped")), Is.EqualTo(columnIsThere ? 0 : 1));
            Assert.That(result.Audit.Where(r => r.Action == "dropped" && r.ObjectType == "table"), Is.Empty, "nor does the count of changes");
        });
    }

    [Test]
    public void UnderWarn_TheChangeIsMadeAndWarned()
    {
        StopDeclaringColumnBAndTableGone();
        var result = Deploy(dropRemovedTables: true, settings: Policy("warn"));

        Assert.Multiple(() =>
        {
            Assert.That(ColumnExists(Kept, "b"), Is.False);
            Assert.That(result.Log.Count(l => l != null && l.StartsWith("WARN") && l.Contains("Destructive change")), Is.EqualTo(2), string.Join("\n", result.Log.Where(l => l?.Contains("Destructive") == true)));
            Assert.That(result.Audit.Single(r => r.Action == "destructive" && r.ObjectName == Qualified(Kept) + ".b").EstimatedRows, Is.EqualTo(1), "the table's rows, from the catalog");
        });
    }

    [Test]
    public void APreviewUnderFail_ListsTheChangesFailsAndChangesNothing()
    {
        StopDeclaringColumnBAndTableGone();
        var result = Deploy(whatIf: true, expectSuccess: false, dropRemovedTables: true, settings: Policy("fail"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Does.Contain("would be refused").And.Contain(Qualified(Kept) + ".b").And.Contain(Qualified(Gone)));
            Assert.That(result.Failure?.Kind, Is.EqualTo("destructive"), "the kind a deploy it refuses is recorded with");
            Assert.That(ColumnExists(Kept, "b"), Is.True);
            Assert.That(RowCount(Gone), Is.EqualTo(1));
        });
    }

    // The refusal is read by people: a row count is grouped by thousands, as the summary writes it, and one row is a row.
    [Test]
    public void TheRefusal_GroupsTheRowCountByThousands()
    {
        var gone = Qualified(Gone);
        Exec(Platform.GetBasePlatform() switch
        {
            Schema.Domain.Platform.SqlServer => $"INSERT INTO {gone} (a) SELECT TOP 5000 1 FROM sys.all_objects x CROSS JOIN sys.all_objects y",
            Schema.Domain.Platform.PostgreSQL => $"INSERT INTO {gone} (a) SELECT 1 FROM generate_series(1, 5000) g; ANALYZE {gone}",
            _ => $"INSERT INTO {gone} (a) SELECT 1 FROM information_schema.COLLATIONS x, information_schema.COLLATIONS y LIMIT 5000",
        });
        if (Platform.GetBasePlatform() == Schema.Domain.Platform.MySQL) Exec($"ANALYZE TABLE {gone}");
        StopDeclaringColumnBAndTableGone();

        var result = Deploy(expectSuccess: false, dropRemovedTables: true, settings: Policy("fail"));

        // The run reports its own rendering of the refused changes. The engine's text, which an in-process caller of the
        // procedure sees, follows it on the error-log line as the exception's message; MySQL and MariaDB cap that message,
        // so they list the changes as status lines in the run log instead.
        var grouped = $@"{System.Text.RegularExpressions.Regex.Escape(gone)} dropped \(about \d{{1,3}}(,\d{{3}})+ rows\)";
        var reported = result.Failure?.Error;
        Assert.That(reported, Is.Not.Null, "the deploy was refused");
        var engineText = Platform.GetBasePlatform() == Schema.Domain.Platform.MySQL
            ? string.Join("\n", result.Log.Where(l => l != null && l.Contains("  Destructive change refused: ")))
            : result.Log.Where(l => l != null && l.StartsWith(ErrorLogMark + reported + " ")).Select(l => l[(ErrorLogMark.Length + reported.Length + 1)..]).FirstOrDefault();
        Assert.That(engineText, Is.Not.Null, "the engine's refusal does not follow the run's report on the error-log line");
        Assert.Multiple(() =>
        {
            Assert.That(reported, Does.Match(grouped), "the table's rows, grouped, in the run's report");
            Assert.That(reported, Does.Contain($"{Qualified(Kept)}.b dropped (about 1 row)"), "one row, in the run's report");
            Assert.That(engineText, Does.Match(grouped), "the table's rows, grouped, in the engine's refusal");
            Assert.That(engineText, Does.Contain($"{Qualified(Kept)}.b dropped (about 1 row)"), "one row, in the engine's refusal");
        });
    }

    // The refusal names each change by its kind: a table the package stopped declaring is one table drop, never a column drop
    // for each of its columns, and the kept table's missing column is a column drop.
    [Test]
    public void UnderFail_ARemovedTableIsRefusedAsOneTableDrop()
    {
        StopDeclaringColumnBAndTableGone();
        var result = Deploy(expectSuccess: false, dropRemovedTables: true, settings: Policy("fail"));

        var refused = result.Audit.Where(r => r.Action == "destructive").Select(r => $"{r.ObjectType} {r.ObjectName} {r.Mode}");
        Assert.That(refused, Is.EquivalentTo(new[] { $"column drop {Qualified(Kept)}.b refused", $"table drop {Qualified(Gone)} refused" }));
    }

    private static Dictionary<string, string> WholeRun(string policy) => new(Policy(policy))
    {
        [SettingsKeys.DropTablesRemovedFromProduct] = "true",
        [SettingsKeys.DropColumnsRemovedFromProduct] = "true",
    };

    // A pipeline gates on the preview's exit code, not on its log: under fail, a preview that would refuse a change exits 2, as
    // a real refusal does, and changes nothing.
    [Test]
    public void APreviewUnderFail_ExitsTwo()
    {
        StopDeclaringColumnBAndTableGone();
        var run = RunDrift("--WhatIf", WholeRun("fail"));

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(ColumnExists(Kept, "b"), Is.True);
            Assert.That(RowCount(Gone), Is.EqualTo(1));
        });
    }

    // Under warn the preview logs each change it would make as a warning, so ExitNonZeroOnWarning turns its exit 0 into 1 and a
    // pipeline that treats warnings as failures stops before the real run.
    [Test]
    public void APreviewUnderWarn_WarnsEachChange_SoExitNonZeroOnWarningExitsOne()
    {
        StopDeclaringColumnBAndTableGone();
        var run = RunDrift("--WhatIf", WholeRun("warn"));
        var warnings = run.Log.Count(l => l != null && l.StartsWith("WARN") && l.Contains("Destructive change"));

        int promoted;
        lock (FactoryContainer.SharedLockObject)
        {
            var saved = FactoryContainer.Resolve<IConfigurationRoot>();
            try
            {
                FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string> { [SettingsKeys.ExitNonZeroOnWarning] = "true" }!).Build());
                promoted = LogBackup.EffectiveExitCode(run.ExitCode, warnings);
            }
            finally
            {
                FactoryContainer.Register<IConfigurationRoot>(saved);
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(warnings, Is.EqualTo(2), string.Join("\n", run.Log.Where(l => l?.Contains("Destructive") == true)));
            Assert.That(promoted, Is.EqualTo(1));
            Assert.That(ColumnExists(Kept, "b"), Is.True, "a preview changes nothing");
        });
    }

    // With the drop hook installed the table is handed to it, not dropped (a recyclebin keeps it). The line says so and names
    // the hook; the row count and the policy's verdict stay as they are, since the hook is the user's code and may drop it.
    private string HookName => Platform.GetBasePlatform() == Schema.Domain.Platform.MySQL ? "SchemaSmith_CustomTableDrop" : "SchemaSmith.CustomTableDrop";

    private void InstallDropHook() => Exec(Platform.GetBasePlatform() switch
    {
        Schema.Domain.Platform.SqlServer => """
            CREATE PROCEDURE SchemaSmith.CustomTableDrop @SchemaName SYSNAME, @TableName SYSNAME, @RetentionDays INT = 90 AS
            BEGIN
              DECLARE @from NVARCHAR(600) = QUOTENAME(@SchemaName) + N'.' + QUOTENAME(@TableName), @to SYSNAME = @TableName + N'_bin'
              EXEC sp_rename @from, @to
            END
            """,
        Schema.Domain.Platform.PostgreSQL => """
            CREATE PROCEDURE "SchemaSmith"."CustomTableDrop"(p_schema_name TEXT, p_table_name TEXT, p_retention_days INT DEFAULT 90)
            LANGUAGE plpgsql AS $$ BEGIN EXECUTE format('ALTER TABLE %I.%I RENAME TO %I', p_schema_name, p_table_name, p_table_name || '_bin'); END $$
            """,
        _ => $$"""
            CREATE PROCEDURE `{{MainDb}}`.`SchemaSmith_CustomTableDrop`(IN p_DatabaseName VARCHAR(64), IN p_TableName VARCHAR(64))
            BEGIN
              SET @ss_hook = CONCAT('RENAME TABLE `', p_DatabaseName, '`.`', p_TableName, '` TO `', p_DatabaseName, '`.`', p_TableName, '_bin`');
              PREPARE ss_hook FROM @ss_hook; EXECUTE ss_hook; DEALLOCATE PREPARE ss_hook;
            END
            """,
    });

    private void RemoveDropHook()
    {
        Exec(Platform.GetBasePlatform() switch
        {
            Schema.Domain.Platform.SqlServer => "DROP PROCEDURE IF EXISTS SchemaSmith.CustomTableDrop",
            Schema.Domain.Platform.PostgreSQL => "DROP PROCEDURE IF EXISTS \"SchemaSmith\".\"CustomTableDrop\"(TEXT, TEXT, INT)",
            _ => $"DROP PROCEDURE IF EXISTS `{MainDb}`.`SchemaSmith_CustomTableDrop`",
        });
        Exec(Drop(Gone + "_bin"));
    }

    [Test]
    public void WithTheDropHook_UnderWarn_TheWarningNamesTheHook_KeepsTheRowCount_AndTheHookTakesTheTable()
    {
        InstallDropHook();
        try
        {
            StopDeclaringColumnBAndTableGone();
            var result = Deploy(dropRemovedTables: true, settings: Policy("warn"));
            var lines = result.Log.Where(l => l != null && l.StartsWith("WARN") && l.Contains("Destructive change")).ToList();

            Assert.Multiple(() =>
            {
                Assert.That(lines, Has.One.Contains($"table {Qualified(Gone)} handed to the drop hook {HookName} (about 1 row)"), string.Join("\n", lines));
                Assert.That(lines, Has.None.Contains($"table {Qualified(Gone)} dropped"));
                Assert.That(lines, Has.One.Contains($"column {Qualified(Kept)}.b dropped"), "a column is still dropped: the hook takes tables only");
                Assert.That(RowCount(Gone + "_bin"), Is.EqualTo(1), "the hook took the table, with its row");
                Assert.That(result.Audit.Single(r => r.Action == "destructive" && r.ObjectName == Qualified(Gone)).Mode, Is.EqualTo("warned"));
            });
        }
        finally
        {
            RemoveDropHook();
        }
    }

    [Test]
    public void WithTheDropHook_UnderFail_TheRefusalNamesTheHook_AndTheTableIsLeftAlone()
    {
        InstallDropHook();
        try
        {
            StopDeclaringColumnBAndTableGone();
            var result = Deploy(expectSuccess: false, dropRemovedTables: true, settings: Policy("fail"));

            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Does.Contain($"table {Qualified(Gone)} handed to the drop hook {HookName} (about 1 row)"), result.Failure?.Error);
                Assert.That(RowCount(Gone), Is.EqualTo(1), "a refused step hands nothing to the hook");
            });
        }
        finally
        {
            RemoveDropHook();
        }
    }

    [Test]
    public void ADropTheDeployWillNotMake_IsNotADestructiveChange()
    {
        StopDeclaringColumnBAndTableGone();
        // DropTablesRemovedFromProduct and DropColumnsRemovedFromProduct off: nothing is dropped, so nothing is refused.
        var result = Deploy(dropRemovedTables: false, keepColumns: true, settings: Policy("fail"));

        Assert.Multiple(() =>
        {
            Assert.That(ColumnExists(Kept, "b"), Is.True);
            Assert.That(result.Audit.Where(r => r.Action == "destructive"), Is.Empty);
        });
    }
}
