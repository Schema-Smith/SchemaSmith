// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.MySQL;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class ModuleCaptureTests : ModuleCaptureSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";

    protected override string DroppingScript(int value) => ModuleCaptureMySqlFamily.DroppingScript(Procedure, value);
    // MariaDB replaces a procedure in place; the script names no DROP, so its grants are never read.
    protected override string AlteringScript(int value) => $"DELIMITER //\nCREATE OR REPLACE PROCEDURE `{Procedure}`() SELECT {value} //\nDELIMITER ;\n";
    protected override string TableJson(string table) => DestructiveChangeMySqlFamily.TableJson(table, ["a"]);
    protected override string TableFileName(string table) => $"{table}.json";
    protected override string DropProcedure => $"DROP PROCEDURE IF EXISTS `{MainDb}`.{Procedure}";
    protected override string DropTable => $"DROP TABLE IF EXISTS `{MainDb}`.{Table}";
    protected override string Grantee => "cap_user";
    protected override void GrantExecute() { foreach (var s in ModuleCaptureMySqlFamily.GrantExecute(MainDb, Procedure)) Exec(s); }
    protected override void DropGrantee() => Exec(ModuleCaptureMySqlFamily.DropGrantee);
    protected override long GrantCount() => Count(ModuleCaptureMySqlFamily.GrantCount(MainDb, Procedure));
    protected override string Definition() => Scalar(ModuleCaptureMySqlFamily.Definition(MainDb, Procedure))?.ToString() ?? "";
    protected override IEnumerable<string> BreakCapturePermissions => ModuleCaptureMySqlFamily.BreakCapturePermissions(MainDb);
    protected override IEnumerable<string> BreakReapplyPermissions => ModuleCaptureMySqlFamily.BreakReapplyPermissions(MainDb);
    protected override IEnumerable<string> BreakExpressionMapRecord => ModuleCaptureMySqlFamily.BreakExpressionMapRecord(MainDb);
    protected override string BreakTheAuditRead => ModuleCaptureMySqlFamily.BreakTheAuditRead;
    protected override string MendTheAuditRead => ModuleCaptureMySqlFamily.MendTheAuditRead;
    protected override string CaptureRemedy => ModuleCaptureMySqlFamily.CaptureRemedy(MainDb);

    private const long Execute = 262144, AlterRoutine = 16777216, GrantOption = 1024;

    // MariaDB 13.1 added DENY. A DROP takes a routine's denies with it, so a script that drops and re-creates the routine
    // left the denied account able to call it, exit 0, with nothing said.
    [Test]
    public void ADroppingScript_PutsBackTheDeniesOfAUserAndARole()
    {
        RequireDeny();
        Exec("CREATE ROLE IF NOT EXISTS cap_role");
        try
        {
            Exec($"DENY EXECUTE ON PROCEDURE `{MainDb}`.`{Procedure}` TO 'cap_user'@'%'");
            Exec($"DENY EXECUTE, ALTER ROUTINE, GRANT OPTION ON PROCEDURE `{MainDb}`.`{Procedure}` TO cap_role");
            Assert.That(Denies(), Is.EquivalentTo(new[] { $"cap_user@%={Execute}", $"cap_role@={Execute + AlterRoutine + GrantOption}" }), "setup");
            WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(202));

            var run = RunDrift("", NoKindle);

            Assert.Multiple(() =>
            {
                Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
                Assert.That(Definition(), Does.Contain("202"), "the script ran");
                Assert.That(Denies(), Is.EquivalentTo(new[] { $"cap_user@%={Execute}", $"cap_role@={Execute + AlterRoutine + GrantOption}" }),
                    "the script's DROP took both denies; the deploy puts each back as it was");
                Assert.That(GrantCount(), Is.EqualTo(1), "and the grant");
            });
        }
        finally
        {
            Exec("DROP ROLE IF EXISTS cap_role");
        }
    }

    // The denies are read from mysql.global_priv, which the helpers' definer may not read. Going on would lose any deny
    // without a word, so the script is refused and nothing changes.
    [Test]
    public void ADroppingScriptWhoseDeniesCannotBeRead_IsRefused_AndChangesNothing()
    {
        RequireDeny();
        Exec($"DENY EXECUTE ON PROCEDURE `{MainDb}`.`{Procedure}` TO 'cap_user'@'%'");
        try
        {
            TheCaptureCannotReadDenies();
            WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(303));

            var run = RunDrift("", NoKindle);

            Assert.Multiple(() =>
            {
                Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
                Assert.That(run.Log, Has.Some.Contains("Could not read the denies on").And.Some.Contains("mysql.global_priv"), run.Describe());
                Assert.That(run.Log, Has.Some.Contains("password hash"), "the remedy says what that table holds: " + run.Describe());
                Assert.That(Definition(), Does.Contain("101").And.Not.Contain("303"), "the script did not run");
                Assert.That(Denies(), Is.EquivalentTo(new[] { $"cap_user@%={Execute}" }), "and the deny is still there");
            });
        }
        finally
        {
            Exec("DROP USER IF EXISTS 'cap_definer'@'%'");
        }
    }

    // A routine that does not exist yet has no deny to lose, so its first deploy reads none and is not refused.
    [Test]
    public void AFirstDeployOfARoutine_IsNotRefused_WhenTheDeniesCannotBeRead()
    {
        RequireDeny();
        Exec(DropProcedure);
        try
        {
            TheCaptureCannotReadDenies();
            WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(707));

            var run = RunDrift("", NoKindle);

            Assert.Multiple(() =>
            {
                Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
                Assert.That(Definition(), Does.Contain("707"), "the routine was created");
            });
        }
        finally
        {
            Exec("DROP USER IF EXISTS 'cap_definer'@'%'");
        }
    }

    // A privilege the renderer cannot name would be lost from the deny it puts back, so the script is refused instead.
    // The bit is written into the stored row only; the capture reads the table, not the server's loaded privileges.
    [Test]
    public void ADroppingScriptWhoseDenyHoldsAnUnknownPrivilege_IsRefused_AndChangesNothing()
    {
        RequireDeny();
        Exec($"DENY EXECUTE ON PROCEDURE `{MainDb}`.`{Procedure}` TO 'cap_user'@'%'");
        Exec("UPDATE mysql.global_priv SET Priv = JSON_SET(Priv, '$.denies[0].bits', 262145) WHERE User = 'cap_user' AND Host = '%'");
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(606));

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("holds a privilege SchemaSmith cannot put back"), run.Describe());
            Assert.That(Definition(), Does.Contain("101").And.Not.Contain("606"), "the script did not run");
        });
    }

    [Test]
    public void WhatIf_ListsTheDenyItWouldPutBack()
    {
        RequireDeny();
        Exec($"DENY EXECUTE ON PROCEDURE `{MainDb}`.`{Procedure}` TO 'cap_user'@'%'");
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(404));

        var whatIf = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(whatIf.Audit.Any(r => r.ObjectType == "procedure" && r.ObjectName == Procedure && r.Action == "wouldReapply"), Is.True,
                "the preview says it would put the permissions back; audit: " + whatIf.DescribeAudit());
            Assert.That(whatIf.Log, Has.Some.Contains($"Would re-apply the grants and denies on {Procedure}"),
                "and says a deny is among them: " + string.Join(" | ", whatIf.Log.Where(l => l != null && l.Contains("apply"))));
            Assert.That(Definition(), Does.Contain("101"), "a preview runs nothing");
            Assert.That(Denies(), Is.EquivalentTo(new[] { $"cap_user@%={Execute}" }), "and the deny is untouched");
        });
    }

    private void RequireDeny()
    {
        var version = Scalar("SELECT VERSION()")?.ToString() ?? "";
        var parts = version.Split('.', '-');
        if (int.Parse(parts[0]) * 100 + int.Parse(parts[1]) < 1301) Assert.Ignore($"DENY arrived in MariaDB 13.1; this server is {version}.");
    }

    private string[] Denies()
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT CONCAT(g.User, '@', g.Host, '=', j.bits) FROM mysql.global_priv g,
              JSON_TABLE(g.Priv, '$.denies[*]' COLUMNS (typ VARCHAR(16) PATH '$.type', db VARCHAR(64) PATH '$.db',
                nm VARCHAR(64) PATH '$.procedure', bits BIGINT PATH '$.bits')) j
             WHERE j.typ = 'procedure' AND j.db = '{MainDb}' AND j.nm = '{Procedure}'
            """;
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        return rows.ToArray();
    }

    // The capture re-created under an account that reads mysql.procs_priv but not mysql.global_priv.
    private void TheCaptureCannotReadDenies()
    {
        Exec("CREATE USER IF NOT EXISTS 'cap_definer'@'%' IDENTIFIED BY 'Cap-definer-pw1!'");
        Exec($"GRANT ALL ON `{MainDb}`.* TO 'cap_definer'@'%'");
        Exec("GRANT SELECT ON mysql.procs_priv TO 'cap_definer'@'%'");
        ReDefineTheCapture("'cap_definer'@'%'");
    }

    // Re-creates the capture under another definer; TearDown's forced re-kindle puts the real one back.
    private void ReDefineTheCapture(string definer)
    {
        string create;
        using (var cmd = Connection.CreateCommand())
        {
            cmd.CommandText = $"SHOW CREATE PROCEDURE `{MainDb}`.SchemaSmith_CapturePermissions";
            using var reader = cmd.ExecuteReader();
            reader.Read();
            create = reader.GetString(2);
        }
        var start = create.IndexOf("DEFINER=", System.StringComparison.Ordinal);
        var end = create.IndexOf(" PROCEDURE", start, System.StringComparison.Ordinal);
        Exec($"DROP PROCEDURE `{MainDb}`.SchemaSmith_CapturePermissions");
        Exec(create[..start] + "DEFINER=" + definer + create[end..]);
    }
}
