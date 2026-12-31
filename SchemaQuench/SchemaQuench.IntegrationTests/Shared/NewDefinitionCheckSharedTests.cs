// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A changed trigger or routine script drops the old object and creates the new one. The server reads the new definition
/// before the old object is dropped: refused, the old one stays as it was, with its grants.
/// </summary>
public abstract class NewDefinitionCheckSharedTests : ObjectScriptDeployFixture
{
    protected const string Trial = "SchemaSmith_Check";
    protected const string Leftover = Trial + "_0123456789abcdef0123456789abcdef";
    protected const string IsATrial = "REGEXP '^SchemaSmith_Check_[0-9a-f]{32}$'";
    private const string Password = "Ndc-user-pw1!";
    protected const string Good = "BEFORE INSERT ON `ndc_t` FOR EACH ROW SET NEW.a = 1";
    private const string UnknownColumn = "BEFORE INSERT ON `ndc_t` FOR EACH ROW SET NEW.nope = 1";
    private const string UnknownPredecessor = "BEFORE INSERT ON `ndc_t` FOR EACH ROW FOLLOWS `ndc_none` SET NEW.a = 1";
    private const string BadSyntax = "BEFORE INSERT ON `ndc_t` FOR EACH ROW BEGIN SELEC 1; END";
    private const string Audited = "AFTER INSERT ON `ndc_t` FOR EACH ROW INSERT INTO `ndc_log` (n) VALUES (NEW.id)";

    protected string Account => $"ndc_{Platform.ToString().ToLowerInvariant()}";

    // The deploying account of two tests creates a trigger, which with binary logging on takes this setting or SUPER.
    private IDisposable _trustFunctionCreators;

    [OneTimeSetUp]
    public void TrustFunctionCreators() => _trustFunctionCreators = ServerGlobalGuard.Set(Platform, MainConnectionString, "log_bin_trust_function_creators", 1);

    [OneTimeTearDown]
    public void RestoreTrustFunctionCreators() => _trustFunctionCreators?.Dispose();

    [SetUp]
    public void CreateTables()
    {
        Clean();
        Exec("CREATE TABLE `ndc_t` (id INT PRIMARY KEY, a INT NULL)");
        Exec("CREATE TABLE `ndc_log` (n INT NOT NULL)");
        Exec($"CREATE USER '{Account}'@'%' IDENTIFIED BY '{Password}'");
        WritePackage("""{ "FolderPath": "Objects", "QuenchSlot": "Objects" }""", "Objects");
    }

    [TearDown]
    public void Clean()
    {
        foreach (var name in new[] { "ndc_g", Trial, Leftover }) Exec($"DROP TRIGGER IF EXISTS `{name}`");
        foreach (var name in new[] { "ndc_p", "ndc_é", Trial, Leftover }) Exec($"DROP PROCEDURE IF EXISTS `{name}`");
        foreach (var name in new[] { "ndc_f", Trial }) Exec($"DROP FUNCTION IF EXISTS `{name}`");
        Exec("DROP EVENT IF EXISTS `ndc_e`");
        Exec($"DROP TABLE IF EXISTS `ndc_t`, `ndc_log`, `{Trial}`, `{Leftover}`");
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
        Exec("DELETE FROM SchemaSmith_ScriptStamp WHERE ScriptPath LIKE '%ndc\\_%'");
    }

    protected static string Script(string kind, string name, string definition) =>
        $"DROP {kind} IF EXISTS `{name}`;\nSET @ss_saved_sql_mode = @@SESSION.sql_mode;\nSET SESSION sql_mode = 'STRICT_TRANS_TABLES';\n"
        + $"DELIMITER //\nCREATE {kind} `{name}`{definition} //\nDELIMITER ;\nSET SESSION sql_mode = @ss_saved_sql_mode;\n";

    protected void Declare(string kind, string name, string definition) => WriteFile("Objects", name + ".sql", Script(kind, name, definition));

    private void DeclareTrigger(string definition) => Declare("TRIGGER", "ndc_g", " " + definition);

    protected string Live(string kind, string name)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = kind == "TRIGGER"
            ? $"SELECT CONCAT_WS('|', CREATED, ACTION_TIMING, ACTION_STATEMENT) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = '{name}'"
            : $"SELECT CONCAT_WS('|', CREATED, ROUTINE_DEFINITION) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_TYPE = '{kind}' AND ROUTINE_NAME = '{name}'";
        return command.ExecuteScalar()?.ToString();
    }

    protected long TrialsLeft() => Count(CountOfTrials);

    private const string CountOfTrials = $"SELECT (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME {IsATrial}) "
        + $"+ (SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_NAME {IsATrial})";

    private static string Said(DeployResult run) => string.Join("\n", run.Log);

    protected IDbConnection Another()
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        return connection;
    }

    protected static object Run(IDbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [TestCase(BadSyntax)]
    [TestCase(UnknownColumn)]
    [TestCase(UnknownPredecessor)]
    public void ARefusedTrigger_StaysAsItWas_AndItsTableIsFreeAtOnce(string definition)
    {
        DeclareTrigger(Good);
        Deploy();
        var before = Live("TRIGGER", "ndc_g");
        DeclareTrigger(definition);
        using var other = Another();
        Run(other, "SET SESSION lock_wait_timeout = 1");

        // The deploy's session is still open here, so a lock it kept would still be held.
        var run = Deploy(expectSuccess: false, configure: quench => quench.AfterDefinitionCheck = () => Run(other, "INSERT INTO `ndc_t` (id) VALUES (1) ON DUPLICATE KEY UPDATE id = id"));

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.Not.Null, "set-up");
            Assert.That(Live("TRIGGER", "ndc_g"), Is.EqualTo(before));
            Assert.That(Said(run), Does.Contain("The server refused the new definition of trigger `ndc_g`").And.Contains("The trigger is unchanged"));
            Assert.That(Count("SELECT COUNT(*) FROM `ndc_t` WHERE a = 1"), Is.EqualTo(1), "another session wrote to the table, and the old trigger fired");
            Assert.That(TrialsLeft(), Is.Zero);
        });
    }

    [TestCase("TRIGGER", "ndc_g", " " + Good)]
    [TestCase("PROCEDURE", "ndc_p", "() SELECT 1")]
    [TestCase("FUNCTION", "ndc_f", "() RETURNS INT DETERMINISTIC RETURN 1")]
    public void AnAcceptedDefinition_IsCheckedUnderItsOwnName_AndReplacesTheOldOne(string kind, string name, string definition)
    {
        Declare(kind, name, definition);
        Deploy();
        Declare(kind, name, definition.Replace("1", "2"));
        using var observer = Another();
        var during = -1L;
        // Before these an account with the grant option cannot drop a routine it creates, so a routine is tried over the old one.
        var version = Version.Parse(System.Text.RegularExpressions.Regex.Match(Scalar("SELECT VERSION()").ToString()!, @"^\d+\.\d+\.\d+").Value);
        var ownName = kind == "TRIGGER" || version >= new Version(10, 2, 17) || version < new Version(10, 0) && version >= new Version(5, 7, 23);

        Deploy(configure: quench => quench.DuringDefinitionCheck = () => during = Convert.ToInt64(Run(observer, CountOfTrials)));

        Assert.Multiple(() =>
        {
            Assert.That(during, Is.EqualTo(ownName ? 1 : -1));
            Assert.That(Live(kind, name), Does.EndWith("2"));
            Assert.That(TrialsLeft(), Is.Zero);
        });
    }

    [TestCase("PROCEDURE", "ndc_p", "() SELECT 1", "() BEGIN SELEC 1; END", "() SELECT 2")]
    [TestCase("FUNCTION", "ndc_f", "() RETURNS INT DETERMINISTIC RETURN 1", "() RETURNS INT DETERMINISTIC RETUR 1", "() RETURNS INT DETERMINISTIC RETURN 2")]
    public void ARefusedRoutine_StaysAsItWas_WithItsGrants(string kind, string name, string good, string bad, string corrected)
    {
        Declare(kind, name, good);
        Deploy();
        Exec($"GRANT EXECUTE ON {kind} `{MainDb}`.`{name}` TO '{Account}'@'%'");
        var before = Live(kind, name);
        Declare(kind, name, bad);

        var run = Deploy(expectSuccess: false);
        var after = Live(kind, name);
        var granted = Granted(name);
        Declare(kind, name, corrected);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.Not.Null, "set-up");
            Assert.That(after, Is.EqualTo(before));
            Assert.That(granted, Is.EqualTo(1));
            Assert.That(Said(run), Does.Contain($"The server refused the new definition of {kind.ToLowerInvariant()} `{name}`"));
            Assert.That(Live(kind, name), Does.EndWith("2"), "the corrected script applies");
            Assert.That(Granted(name), Is.EqualTo(1), "and keeps the grant");
            Assert.That(TrialsLeft(), Is.Zero);
        });
    }

    // The server takes each pair for one name, so the script's DROP takes away the routine that is there.
    [TestCase("ndc_p", "NDC_P")]
    [TestCase("ndc_é", "ndc_e")]
    [TestCase("ndc_e", "ndc_é")]
    public void ARefusedRoutine_SpelledAnotherWay_StaysToo(string live, string declared)
    {
        Exec($"CREATE PROCEDURE `{live}`() SELECT 1");
        Assert.That(Count($"SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_NAME = '{declared}'"), Is.EqualTo(1), "set-up: one name to the server");
        Declare("PROCEDURE", declared, "() BEGIN SELEC 1; END");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Said(run), Does.Contain("The server refused the new definition of procedure"));
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_NAME = '{live}'"), Is.EqualTo(1), Said(run));
        });
    }

    // The next script reads its own text under the session's mode, not under the refused one's.
    [Test]
    public void ARefusedScript_LeavesTheSessionsModeAsItWas()
    {
        DeclareTrigger(Good);
        Deploy();
        DeclareTrigger(BadSyntax);
        WriteFile("Objects", "ndc_p.sql", "DROP PROCEDURE IF EXISTS `ndc_p`;\nDELIMITER //\nCREATE PROCEDURE `ndc_p`() SELECT @@sql_mode //\nDELIMITER ;\n");

        Deploy(expectSuccess: false);

        Assert.That(Scalar("SELECT SQL_MODE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_NAME = 'ndc_p'"),
            Is.EqualTo(Scalar("SELECT @@SESSION.sql_mode")));
    }

    protected long Granted(string name) =>
        Count($"SELECT COUNT(*) FROM mysql.procs_priv WHERE User = '{Account}' AND Routine_name = '{name}' AND FIND_IN_SET('Execute', Proc_priv) > 0");

    [Test]
    public void ARefusedEventScript_LeavesTheEvent()
    {
        Declare("EVENT", "ndc_e", " ON SCHEDULE EVERY 1 YEAR STARTS '2037-01-01' DISABLE DO SET @ndc = 1");
        Deploy();
        Declare("EVENT", "ndc_e", " ON SCHEDULE EVERY 1 YEAR STARTS '2037-01-01' DISABLE DO SELEC 1");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Scalar("SELECT EVENT_DEFINITION FROM information_schema.EVENTS WHERE EVENT_SCHEMA = DATABASE() AND EVENT_NAME = 'ndc_e'"), Is.EqualTo("SET @ndc = 1"));
            Assert.That(Said(run), Does.Contain("The server refused the new definition of event `ndc_e`"));
        });
    }

    [Test]
    public void ATableAnotherSessionHolds_StopsTheScriptAtTheLimit_WithTheTriggerInPlace()
    {
        DeclareTrigger(Good);
        Deploy();
        var before = Live("TRIGGER", "ndc_g");
        DeclareTrigger(Good.Replace("1", "2"));
        using var holder = Another();
        Run(holder, "BEGIN");
        Run(holder, "SELECT COUNT(*) FROM `ndc_t`");
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var run = Deploy(expectSuccess: false, settings: new Dictionary<string, string> { ["Target:LockTimeoutSeconds"] = "2" });
        var took = clock.Elapsed;
        Run(holder, "ROLLBACK");

        Assert.Multiple(() =>
        {
            Assert.That(Live("TRIGGER", "ndc_g"), Is.EqualTo(before));
            Assert.That(run.Failure?.ToString() + Said(run), Does.Contain("ndc_g").And.Contains("gave up waiting for a lock after 2 s (Target:LockTimeoutSeconds)"));
            Assert.That(took, Is.LessThan(TimeSpan.FromSeconds(60)));
        });
    }

    [Test]
    public void AnInsertDuringTheCheck_Waits_AndFiresOneTrigger()
    {
        DeclareTrigger(Audited);
        Deploy();
        DeclareTrigger(Audited.Replace("(NEW.id)", "(NEW.id + 0)"));
        using var writer = Another();
        using var observer = Another();
        var writerId = Convert.ToInt64(Run(writer, "SELECT CONNECTION_ID()"));
        Task inserting = null;
        var trialWasThere = false;
        string state = null;
        var logged = -1L;

        Deploy(configure: quench => quench.DuringDefinitionCheck = () =>
        {
            trialWasThere = Convert.ToInt64(Run(observer, $"SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME {IsATrial}")) == 1;
            inserting = Task.Run(() => Run(writer, "INSERT INTO `ndc_t` (id) VALUES (7)"));
            for (var i = 0; i < 50 && !inserting.IsCompleted && state?.Contains("lock", StringComparison.OrdinalIgnoreCase) != true; i++)
            {
                System.Threading.Thread.Sleep(100);
                state = Run(observer, $"SELECT STATE FROM information_schema.PROCESSLIST WHERE ID = {writerId}")?.ToString();
            }
            logged = inserting.IsCompleted ? 1 : 0;
        });
        Assert.That(inserting, Is.Not.Null, "the check ran");
        Assert.That(inserting!.Wait(TimeSpan.FromSeconds(30)), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(trialWasThere, Is.True, "the insert was sent while the check's own trigger was on the table");
            Assert.That(state, Does.Contain("lock").IgnoreCase, "and waited");
            Assert.That(logged, Is.Zero);
            Assert.That(Count("SELECT COUNT(*) FROM `ndc_log` WHERE n = 7"), Is.EqualTo(1));
        });
    }

    [Test]
    public void AnErrorDuringTheCheck_LeavesNoLockAndNoTrial()
    {
        DeclareTrigger(Good);
        Deploy();
        DeclareTrigger(Good.Replace("1", "2"));
        using var other = Another();
        Run(other, "SET SESSION lock_wait_timeout = 1");

        var run = Deploy(expectSuccess: false, configure: quench =>
        {
            quench.DuringDefinitionCheck = () => throw new DataException("ndc: stopped in between");
            quench.AfterDefinitionCheck = () => Run(other, "INSERT INTO `ndc_t` (id) VALUES (1) ON DUPLICATE KEY UPDATE id = id");
        });

        Assert.Multiple(() =>
        {
            Assert.That(Said(run), Does.Contain("ndc: stopped in between"));
            Assert.That(Count("SELECT COUNT(*) FROM `ndc_t` WHERE a = 1"), Is.EqualTo(1));
            Assert.That(TrialsLeft(), Is.Zero);
        });
    }

    [Test]
    public void ACheckLeftByAKilledRun_IsDroppedByTheNextOne_EvenWithNothingChanged()
    {
        DeclareTrigger(Good);
        Deploy();
        var unchanged = Script("TRIGGER", "ndc_g", " " + Good);
        DeclareTrigger(Good.Replace("1", "2"));
        using var killer = Another();
        try
        {
            Deploy(expectSuccess: false, configure: quench => quench.DuringDefinitionCheck = () =>
            {
                Run(killer, $"KILL CONNECTION {quench.MainSessionId}");
                throw new OperationCanceledException("ndc: killed");
            });
        }
        catch (OperationCanceledException) { /* how the run ends is not what is asked here */ }
        var left = TrialsLeft();
        WriteFile("Objects", "ndc_g.sql", unchanged);

        var preview = Deploy(whatIf: true);
        var leftByThePreview = TrialsLeft();
        var next = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(left, Is.EqualTo(1), "set-up: the killed run left its check behind");
            Assert.That(leftByThePreview, Is.EqualTo(1), "a preview changes nothing");
            Assert.That(preview.Log.Where(l => l.Contains(Trial)), Is.Empty);
            Assert.That(TrialsLeft(), Is.Zero);
            Assert.That(next.Log, Has.Exactly(1).Matches($"Dropped trigger `{Trial}_[0-9a-f]{{32}}`, left by a stopped deploy"), Said(next));
        });
    }

    // The name used to be the same for every deploy, and a stopped one left a row that claimed it: whatever stood under it
    // then was dropped by the next deploy.
    [Test]
    public void AUsersObjectsNamedLikeTheCheck_StayAfterAStoppedDeploy_AndTheScriptsRun()
    {
        DeclareTrigger(Good);
        Declare("PROCEDURE", "ndc_p", "() SELECT 1");
        Deploy();
        Exec($"CREATE TRIGGER `{Trial}` AFTER INSERT ON `ndc_t` FOR EACH ROW SET @ndc = 1");
        Exec($"CREATE PROCEDURE `{Trial}`() SELECT 3");
        Exec($"CREATE PROCEDURE `{Leftover}`() SELECT 4");
        var (trigger, procedure) = (Live("TRIGGER", Trial), Live("PROCEDURE", Trial));
        DeclareTrigger(Good.Replace("1", "2"));
        Declare("PROCEDURE", "ndc_p", "() SELECT 2");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That((Live("TRIGGER", Trial), Live("PROCEDURE", Trial)), Is.EqualTo((trigger, procedure)));
            Assert.That(Live("PROCEDURE", Leftover), Is.Null, "what the stopped deploy left goes");
            Assert.That(run.Log, Has.Exactly(1).Contains($"Dropped procedure `{Leftover}`, left by a stopped deploy"), Said(run));
            Assert.That(Live("TRIGGER", "ndc_g"), Does.EndWith("2"));
            Assert.That(Live("PROCEDURE", "ndc_p"), Does.EndWith("SELECT 2"));
        });
    }

    /// <summary>What an account that cannot lock the table gets for a trigger naming a column the table lacks.</summary>
    protected DeployResult DeployAnUnknownColumnWithoutTheLockRight(out string before) => DeployWithoutTheLockRight(UnknownColumn, out before);

    protected DeployResult DeployWithoutTheLockRight(string definition, out string before, Action<DatabaseQuench> configure = null)
    {
        DeclareTrigger(Good);
        Deploy();
        before = Live("TRIGGER", "ndc_g");
        Exec($"GRANT ALL ON `{MainDb}`.* TO '{Account}'@'%'");
        Exec($"REVOKE LOCK TABLES ON `{MainDb}`.* FROM '{Account}'@'%'");
        DeclareTrigger(definition);
        return Deploy(expectSuccess: false, login: (Account, Password), configure: configure);
    }

    [Test]
    public void AnAccountThatCannotLock_StillKeepsATriggerWithASyntaxError()
    {
        DeclareTrigger(Good);
        Deploy();
        var before = Live("TRIGGER", "ndc_g");
        Exec($"GRANT ALL ON `{MainDb}`.* TO '{Account}'@'%'");
        Exec($"REVOKE LOCK TABLES ON `{MainDb}`.* FROM '{Account}'@'%'");
        DeclareTrigger(BadSyntax);

        Deploy(expectSuccess: false, login: (Account, Password));

        Assert.That(Live("TRIGGER", "ndc_g"), Is.EqualTo(before));
    }
}
