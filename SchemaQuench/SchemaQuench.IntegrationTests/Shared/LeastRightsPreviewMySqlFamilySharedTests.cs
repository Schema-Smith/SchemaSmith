// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB: --WhatIf and --Drift by an account holding exactly the rights "Least rights for previews" lists
/// (schemaquench.md) and the CHANGELOG repeats: SELECT, SHOW VIEW and EXECUTE on the database, CREATE TEMPORARY TABLES,
/// and INSERT on SchemaSmith_ChangeAudit and SchemaSmith_StatusMessages. Against a package with a pending column change,
/// index change and foreign key, each run gives its full answer with the documented exit code, and nothing in its log is
/// a refusal or a warning.
/// </summary>
[NonParallelizable]
public abstract class LeastRightsPreviewMySqlFamilySharedTests : ObjectScriptDeployFixture
{
    private const string Account = "ss_least_preview", AccountPassword = "Least-Preview-2026x";

    private static string ParentJson => """
        { "Name": "`lr_parent`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false} ],
          "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"} ] }
        """;

    private static string ChildJson(bool changed) => $$"""
        { "Name": "`lr_child`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`pid`","DataType":"INT","Nullable":true},
                                             {"Name":"`note`","DataType":"VARCHAR({{(changed ? 50 : 20)}})","Nullable":true} ],
          "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"},
                       {"Name":"`ix_lr_note`","IndexColumns":"{{(changed ? "`note`, `id`" : "`note`")}}"},
                       {"Name":"`ux_lr_note`","Unique":true,"IndexColumns":"{{(changed ? "`note`, `pid`" : "`note`")}}"},
                       {"Name":"`ix_lr_pid`","IndexColumns":"`pid`"} ]
          {{(changed ? ""","ForeignKeys": [ { "Name": "`fk_lr_parent`", "Columns": "`pid`", "RelatedTable": "`lr_parent`", "RelatedColumns": "`id`" } ]""" : "")}} }
        """;

    private IReadOnlyDictionary<string, string> AsTheAccount => new Dictionary<string, string>
    {
        ["Target:User"] = Account, ["Target:Password"] = AccountPassword, ["KindleTheForge"] = "false",
    };

    [SetUp]
    public void AnAccountWithTheDocumentedPreviewRights()
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        DropThem();
        WritePackage("");
        WriteFile("Tables", "lr_parent.json", ParentJson);
        WriteFile("Tables", "lr_child.json", ChildJson(changed: false));
        Deploy();
        Exec($"CREATE USER '{Account}'@'%' IDENTIFIED BY '{AccountPassword}'");
        Exec($"GRANT SELECT, SHOW VIEW, EXECUTE, CREATE TEMPORARY TABLES ON `{MainDb}`.* TO '{Account}'@'%'");
        Exec($"GRANT INSERT ON `{MainDb}`.`SchemaSmith_ChangeAudit` TO '{Account}'@'%'");
        Exec($"GRANT INSERT ON `{MainDb}`.`SchemaSmith_StatusMessages` TO '{Account}'@'%'");
        WriteFile("Tables", "lr_child.json", ChildJson(changed: true));
    }

    [TearDown]
    public void DropThem()
    {
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`lr_child`, `{MainDb}`.`lr_parent`");
    }

    private static IEnumerable<string> Trouble(IEnumerable<string> log) => log.Where(l => l != null
        && (l.StartsWith("WARN", StringComparison.Ordinal) || l.StartsWith("ERROR", StringComparison.Ordinal) || l.StartsWith(ErrorLogMark, StringComparison.Ordinal)
            || l.Contains("denied", StringComparison.OrdinalIgnoreCase) || l.Contains("could not", StringComparison.OrdinalIgnoreCase)));

    [Test]
    public void ADriftCheck_ByTheDocumentedAccount_ReportsEveryPendingChange_WithoutAWarning()
    {
        var run = RunDrift("--Drift", AsTheAccount);
        var changes = run.Report?.Targets.SelectMany(t => t.Changes).Select(c => $"{c.ObjectType} {c.ObjectName} {c.Action}").ToList() ?? [];
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(5), run.Describe());
            Assert.That(changes, Has.Some.Contains("note"), "the column change: " + run.Describe());
            Assert.That(changes, Has.Some.Contains("ix_lr_note"), "the index change: " + run.Describe());
            Assert.That(changes, Has.Some.Contains("ux_lr_note"), "the unique index change: " + run.Describe());
            Assert.That(changes, Has.Some.Contains("fk_lr_parent"), "the foreign key: " + run.Describe());
            Assert.That(Trouble(run.Log), Is.Empty, run.Describe());
        });
    }

    [Test]
    public void AWhatIf_ByTheDocumentedAccount_PlansEveryPendingChange_WithoutAWarning()
    {
        var run = RunDrift("--WhatIf", AsTheAccount);
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("lr_child").And.Contains("note").And.Contains("50"), "the column change: " + run.Describe());
            Assert.That(run.Log, Has.Some.Contains("ix_lr_note"), "the index change: " + run.Describe());
            Assert.That(run.Log, Has.Some.Contains("ux_lr_note"), "the unique index change: " + run.Describe());
            Assert.That(run.Log, Has.Some.Contains("fk_lr_parent"), "the foreign key: " + run.Describe());
            Assert.That(Trouble(run.Log), Is.Empty, run.Describe());
        });
    }
}
