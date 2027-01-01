// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB: every grant a routine's DROP takes off is put back, however many there are. One aggregate was cut
/// at group_concat_max_len, or failed there in strict mode, and the log blamed a missing right. A stored routine keeps the
/// sql_mode it was created under, so the capture and the put-back are created again under the mode each case names.
/// </summary>
[NonParallelizable]
public abstract class ManyGranteesSharedTests : ObjectScriptDeployFixture
{
    protected sealed override string ProductName => "ManyGranteesProduct";
    private const string AccountPrefix = "ss_many_grantees_account_";
    private const string Definer = "ss_many_definer";
    private static readonly string Procedure = "p_many_".PadRight(64, 'x');
    private static readonly Dictionary<string, string> NoKindle = new() { ["KindleTheForge"] = "false" };

    // 64 KB, what a TEXT variable holds, and some more.
    private string[] Accounts => Enumerable.Range(0, 66_000 / Grant("").Length + 1).Select(i => $"'{AccountPrefix}{i:D4}'@'%'").ToArray();

    private string Grant(string to) => $"GRANT EXECUTE ON PROCEDURE `{MainDb}`.`{Procedure}` TO {to}";
    private string DropProcedure => $"DROP PROCEDURE IF EXISTS `{MainDb}`.`{Procedure}`";

    private long GrantCount() => Count($"SELECT COUNT(*) FROM mysql.procs_priv WHERE CONVERT(Db USING utf8mb4) COLLATE utf8mb4_general_ci = '{MainDb}' "
                                       + $"AND Routine_name = '{Procedure}' AND User LIKE '{AccountPrefix}%' AND FIND_IN_SET('Execute', Proc_priv) > 0");

    [SetUp]
    public void AProcedureWithManyGrantees()
    {
        CleanUp();
        WritePackage("""{ "FolderPath": "Procedures", "QuenchSlot": "Objects", "ObjectType": "Procedures" }""", "Procedures");
        WriteProcedure(1);
        Deploy();
        Exec("CREATE USER " + string.Join(", ", Accounts.Select(a => a + " IDENTIFIED BY 'Many-user-pw1!'")));
        Exec(Grant(string.Join(", ", Accounts)));
    }

    [TearDown]
    public void TheHelpersBackAndTheAccountsGone()
    {
        // A current stamp skips the kindle, so the changed helpers are put back by force.
        try { RunDrift("--ForceReKindle", new Dictionary<string, string>()); }
        finally { CleanUp(); }
    }

    private void CleanUp()
    {
        Exec(DropProcedure);
        Exec("DROP USER IF EXISTS " + string.Join(", ", Accounts.Append($"'{Definer}'@'%'")));
    }

    private void WriteProcedure(int value) =>
        WriteFile("Procedures", "p_many.sql", $"DROP PROCEDURE IF EXISTS `{Procedure}`;\nDELIMITER //\nCREATE PROCEDURE `{Procedure}`() SELECT {value} //\nDELIMITER ;\n");

    [TestCase("STRICT_TRANS_TABLES")]
    [TestCase("")]
    public void EveryGrantIsPutBack(string sqlMode)
    {
        foreach (var helper in new[] { "SchemaSmith_CapturePermissions", "SchemaSmith_ReapplyPermissions" }) CreateAgain(helper, sqlMode: sqlMode);
        var granted = GrantCount();
        Assert.That(granted, Is.EqualTo(Accounts.Length), "setup: every account holds the grant");
        WriteProcedure(2);

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.Describe());
            Assert.That(Scalar($"SELECT ROUTINE_DEFINITION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{MainDb}' AND ROUTINE_NAME = '{Procedure}'")?.ToString(),
                Does.Contain("SELECT 2"), "the script dropped the procedure and made it again");
            Assert.That(GrantCount(), Is.EqualTo(granted));
        });
    }

    [Test]
    public void AReadThatIsRefused_NamesTheRightItNeeds()
    {
        TheCaptureRunsAsAnAccountThatCannotReadTheGrants();

        Assert.That(WhatTheCaptureSays(), Does.Contain("could not be read (SELECT on mysql.procs_priv is needed)"));
    }

    [Test]
    public void GrantsThatCannotBeRead_AreAWarningThatCounts_UntilTheRightIsGiven()
    {
        TheCaptureRunsAsAnAccountThatCannotReadTheGrants();
        WriteProcedure(2);

        var preview = RunDrift("--WhatIf --ExitNonZeroOnWarning", NoKindle);
        var run = RunDrift("--ExitNonZeroOnWarning", NoKindle);

        Assert.Multiple(() =>
        {
            foreach (var each in new[] { preview, run })
            {
                Assert.That(each.ExitCode, Is.EqualTo(1), each.Describe());
                Assert.That(each.Log, Has.Some.StartsWith("WARN").And.Some.Contains($"The grants on PROCEDURE {Procedure} could not be read"), each.Describe());
            }
        });

        // A routine the script makes for the first time has no grant to lose.
        Exec(DropProcedure);
        WriteProcedure(3);
        var first = RunDrift("--ExitNonZeroOnWarning", NoKindle);
        Exec(Grant($"'{AccountPrefix}0000'@'%'"));
        Exec($"GRANT SELECT ON mysql.procs_priv TO '{Definer}'@'%'");
        WriteProcedure(4);
        var granted = RunDrift("--ExitNonZeroOnWarning", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(first.ExitCode, Is.Zero, first.Describe());
            Assert.That(granted.ExitCode, Is.Zero, granted.Describe());
            Assert.That(GrantCount(), Is.EqualTo(1), "the grant is back");
        });
    }

    [Test]
    public void AReadThatFailsOtherwise_SaysWhatTheServerSaid()
    {
        Exec("DROP FUNCTION SchemaSmith_EscapeBackticks");
        Exec("CREATE FUNCTION SchemaSmith_EscapeBackticks(p_Name TEXT) RETURNS TEXT DETERMINISTIC NO SQL BEGIN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'broken on purpose'; RETURN p_Name; END");

        Assert.That(WhatTheCaptureSays(), Does.Contain("could not be read (broken on purpose)").And.Not.Contain("is needed"));
    }

    private void TheCaptureRunsAsAnAccountThatCannotReadTheGrants()
    {
        Exec($"CREATE USER '{Definer}'@'%' IDENTIFIED BY 'Many-user-pw1!'");
        Exec($"GRANT ALL ON `{MainDb}`.* TO '{Definer}'@'%'");
        CreateAgain("SchemaSmith_CapturePermissions", definer: $"'{Definer}'@'%'");
        // MariaDB 13.1 also reads the denies, and refuses where it cannot: not what these tests are about.
        if (Platform == Platform.MariaDb && Count("SELECT SchemaSmith_ServerVersionNum()") >= 1301) Exec($"GRANT SELECT ON mysql.global_priv TO '{Definer}'@'%'");
    }

    private string WhatTheCaptureSays()
    {
        Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
        Exec($"CALL SchemaSmith_CapturePermissions('{MainDb}', '{Procedure}', 'PROCEDURE')");
        return Scalar("SELECT Message FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()")?.ToString() ?? "";
    }

    // TearDown's forced re-kindle puts the shipped one back.
    private void CreateAgain(string helper, string definer = null, string sqlMode = null)
    {
        string create;
        using (var cmd = Connection.CreateCommand())
        {
            cmd.CommandText = $"SHOW CREATE PROCEDURE `{MainDb}`.{helper}";
            using var reader = cmd.ExecuteReader();
            reader.Read();
            create = reader.GetString(2);
        }
        if (definer != null)
        {
            var start = create.IndexOf("DEFINER=", StringComparison.Ordinal);
            create = create[..start] + "DEFINER=" + definer + create[create.IndexOf(" PROCEDURE", start, StringComparison.Ordinal)..];
        }
        var mode = Scalar("SELECT @@SESSION.sql_mode")?.ToString();
        Exec($"DROP PROCEDURE `{MainDb}`.{helper}");
        if (sqlMode != null) Exec($"SET SESSION sql_mode = '{sqlMode}'");
        try { Exec(create); }
        finally { Exec($"SET SESSION sql_mode = '{mode}'"); }
    }
}
