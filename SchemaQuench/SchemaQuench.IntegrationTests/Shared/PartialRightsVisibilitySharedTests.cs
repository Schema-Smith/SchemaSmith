// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB: a deploy account with rights on only some of the declared tables. Its own catalog does not show a
/// table it holds no privilege on, nor the columns of one it holds a column privilege on, while SchemaSmith's helpers can.
/// Compared half-blind, such a table had its existing primary key planned as new. Each run (deploy, --WhatIf, --Drift)
/// now names those tables and stops before anything is compared, as on SQL Server and PostgreSQL.
/// </summary>
[NonParallelizable]
public abstract class PartialRightsVisibilitySharedTests : ObjectScriptDeployFixture
{
    private const string Account = "ss_partial_rights", AccountPassword = "Partial-Rights-2026x";
    private static readonly string[] Tables = ["pr_full", "pr_hidden", "pr_cols"];

    private static string TableJson(string table, int noteLength) => $$"""
        { "Name": "`{{table}}`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`note`","DataType":"VARCHAR({{noteLength}})","Nullable":true} ],
          "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"} ] }
        """;

    private IReadOnlyDictionary<string, string> AsTheAccount => new Dictionary<string, string>
    {
        ["Target:User"] = Account, ["Target:Password"] = AccountPassword, ["KindleTheForge"] = "false",
    };

    [SetUp]
    public void AnAccountWithRightsOnSomeTables()
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        DropThem();
        WritePackage("");
        foreach (var t in Tables) WriteFile("Tables", t + ".json", TableJson(t, 20));
        Deploy();
        Exec($"CREATE USER '{Account}'@'%' IDENTIFIED BY '{AccountPassword}'");
        Exec($"GRANT EXECUTE, CREATE TEMPORARY TABLES ON `{MainDb}`.* TO '{Account}'@'%'");
        foreach (var t in Scalar($"SELECT GROUP_CONCAT(TABLE_NAME) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME LIKE 'SchemaSmith%'")!.ToString()!.Split(','))
            Exec($"GRANT SELECT, INSERT, UPDATE, DELETE ON `{MainDb}`.`{t}` TO '{Account}'@'%'");
        Exec($"GRANT ALL ON `{MainDb}`.`pr_full` TO '{Account}'@'%'");
        Exec($"GRANT SELECT (id) ON `{MainDb}`.`pr_cols` TO '{Account}'@'%'");
        WriteFile("Tables", "pr_full.json", TableJson("pr_full", 50));
    }

    [TearDown]
    public void DropThem()
    {
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
        Exec($"DROP TABLE IF EXISTS {string.Join(", ", Tables.Select(t => $"`{MainDb}`.`{t}`"))}");
    }

    private long NoteLength => Count($"SELECT CHARACTER_MAXIMUM_LENGTH FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'pr_full' AND COLUMN_NAME = 'note'");

    private static void AssertNamedAndNothingPlanned(string refusal, IEnumerable<string> log, string run)
    {
        Assert.That(refusal ?? "(the run did not stop)", Does.Contain("pr_hidden").And.Contain("pr_cols").And.Contain("Grant this account a privilege on the whole table"),
            $"{run}: the tables this account cannot fully see are not named");
        Assert.That(refusal ?? "", Does.Not.Contain("pr_full"), $"{run}: a table the account sees in full was named");
        Assert.That(log.Where(l => l != null && l.Contains("Add primary key", StringComparison.Ordinal)), Is.Empty, $"{run}: a key was planned for a table compared half-blind");
    }

    [Test]
    public void ADeploy_NamesTheTablesItCannotFullySee_AndChangesNothing()
    {
        var run = RunDrift("", AsTheAccount);
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2));
            AssertNamedAndNothingPlanned(run.Refusal ?? string.Join(" | ", run.Log.Where(l => l != null && l.Contains("pr_"))), run.Log, "deploy");
            Assert.That(NoteLength, Is.EqualTo(20), "the deploy changed a table before stopping");
        });
    }

    [TestCase("--WhatIf")]
    [TestCase("--Drift")]
    public void APreview_NamesTheTablesItCannotFullySee_AndPlansNothingForThem(string mode)
    {
        var run = RunDrift(mode, AsTheAccount);
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), mode);
            AssertNamedAndNothingPlanned(run.Refusal ?? string.Join(" | ", run.Log.Where(l => l != null && l.Contains("pr_"))), run.Log, mode);
        });
    }
}
