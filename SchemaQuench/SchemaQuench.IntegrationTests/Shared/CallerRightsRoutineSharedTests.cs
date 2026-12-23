// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using MySqlConnector;
using NUnit.Framework;
using Schema.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// SchemaSmith_ExecuteOnline and SchemaSmith_ReapplyPermissions run the statements they are given. Called directly they
/// run with the caller's rights: an account that may only read and execute cannot alter, drop or grant through them.
/// </summary>
[NonParallelizable]
public abstract class CallerRightsRoutineSharedTests : ObjectScriptDeployFixture
{
    private const string Account = "ss_caller_rights", AccountPassword = "Caller-Rights-2026x";
    private const string Table = "crr_t", Victim = "crr_victim";

    [SetUp]
    public void AnAccountThatMayOnlyReadAndExecute()
    {
        MySqlConnection.ClearAllPools();
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`, `{MainDb}`.`{Victim}`");
        Exec($"CREATE TABLE `{MainDb}`.`{Table}` (id INT PRIMARY KEY, note VARCHAR(20))");
        Exec($"CREATE TABLE `{MainDb}`.`{Victim}` (id INT PRIMARY KEY)");
        Exec($"CREATE USER '{Account}'@'%' IDENTIFIED BY '{AccountPassword}'");
        Exec($"GRANT SELECT, EXECUTE ON `{MainDb}`.* TO '{Account}'@'%'");
        WritePackage("");
        Deploy();
    }

    [TearDown]
    public void DropThem()
    {
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`, `{MainDb}`.`{Victim}`");
    }

    private string CallAsTheAccount(string sql)
    {
        var builder = new MySqlConnectionStringBuilder(MainConnectionString) { UserID = Account, Password = AccountPassword, Pooling = false };
        using var connection = new MySqlConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        try
        {
            command.ExecuteNonQuery();
            return null;
        }
        catch (MySqlException e)
        {
            return e.Message;
        }
    }

    private static string Quoted(string sql) => sql.Replace("'", "''", StringComparison.Ordinal);

    [Test]
    public void ExecuteOnline_CalledDirectly_CannotAlterOrDrop()
    {
        var alter = CallAsTheAccount($"CALL SchemaSmith_ExecuteOnline('{Quoted($"ALTER TABLE `{MainDb}`.`{Table}` MODIFY note VARCHAR(60) NULL")}', 'OFF', 0, 0, '{MainDb}', '{Table}', @f)");
        var drop = CallAsTheAccount($"CALL SchemaSmith_ExecuteOnline('{Quoted($"DROP TABLE `{MainDb}`.`{Victim}`")}', 'OFF', 0, 0, '{MainDb}', '{Victim}', @f)");

        Assert.Multiple(() =>
        {
            Assert.That(alter ?? "(it ran)", Does.Contain("denied"), "the ALTER ran with more than the caller's rights");
            Assert.That(Scalar($"SELECT CHARACTER_MAXIMUM_LENGTH FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND COLUMN_NAME = 'note'")?.ToString(),
                Is.EqualTo("20"), "the column changed");
            Assert.That(drop ?? "(it ran)", Does.Contain("denied"), "the DROP ran with more than the caller's rights");
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Victim}'"), Is.EqualTo(1), "the table was dropped");
        });
    }

    // The statistics-cache restore builds a SET from a session variable the caller sets, and runs with the installer's
    // rights: text there was SQL, and a SET may assign global variables (MySQL 8 with 2.8.0's helpers: max_connections
    // 151 -> 7 for an account holding only SELECT and EXECUTE).
    [Test]
    public void TheStatisticsCacheRestore_DoesNotRunTextTheCallerSets()
    {
        using var onlySetter = ServerGlobalGuard.Variable(Platform, MainConnectionString, "connect_timeout");
        var before = Convert.ToInt64(Scalar("SELECT @@GLOBAL.connect_timeout"));
        try
        {
            CallAsTheAccount($"SET @ss_saved_stats_expiry = '0, @@GLOBAL.connect_timeout = {before + 1}'; CALL SchemaSmith_RestoreStatisticsCache()");
            Assert.That(Convert.ToInt64(Scalar("SELECT @@GLOBAL.connect_timeout")), Is.EqualTo(before), "a global variable was set through the restore");
        }
        finally
        {
            Exec($"SET GLOBAL connect_timeout = {before}");
        }
    }

    // A regression guard, not a proof: none of these routines runs text a caller supplies today, so no change to the quoting
    // turns these red. WaitForTable only prepares its statement (opening the table is the wait) and never executes it; the
    // other four keep every name in a variable the statement reads. The guard is for a later change that starts running
    // what they build. Each is called with names crafted to break out of a statement -- a backtick, a quote, a comment, a
    // closing parenthesis, a subquery, INTO @var, INTO OUTFILE, a name long enough to overflow the quoting -- and none may
    // set a variable, change a global or create anything. The first two name a table that exists, then add an assignment.
    private string[] CraftedNames() =>
    [
        $"{Table}` LIMIT 0), (SELECT @ss_injected := 1) -- ",
        $"{MainDb}`.`{Table}` LIMIT 0), (SELECT @ss_injected := 1) -- ",
        "x` LIMIT 0) UNION SELECT 1 INTO @ss_injected -- ",
        "x' ) UNION SELECT 1 INTO @ss_injected; -- ",
        "x`) INTO OUTFILE '/tmp/ss_injected' -- ",
        "x`, (SELECT @@GLOBAL.connect_timeout INTO @ss_injected)) -- ",
        "x/* */`); CREATE TABLE ss_injected (i INT); -- ",
        new string('`', 200),
    ];

    [TestCase("CALL SchemaSmith_WaitForTable({0}, {1}, @ss_out)")]
    [TestCase("CALL SchemaSmith_InnodbTableName({0}, {1}, @ss_out)")]
    [TestCase("CALL SchemaSmith_GenerateTableJSON({0}, {1})")]
    [TestCase("CALL SchemaSmith_TableTablespace({0}, {1}, @ss_out)")]
    [TestCase("CALL SchemaSmith_TableDataDirectory({0}, {1}, @ss_out)")]
    public void ARoutineThatBuildsAStatement_RunsNoTextACraftedNameCarries(string call)
    {
        var timeout = Convert.ToInt64(Scalar("SELECT @@GLOBAL.connect_timeout"));
        foreach (var crafted in CraftedNames())
        {
            var literal = "'" + crafted.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "'";
            var builder = new MySqlConnectionStringBuilder(MainConnectionString) { UserID = Account, Password = AccountPassword, Pooling = false, AllowUserVariables = true };
            using var connection = new MySqlConnection(builder.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SET @ss_injected = NULL";
            command.ExecuteNonQuery();
            foreach (var args in new[] { (literal, $"'{Table}'"), ($"'{MainDb}'", literal) })
            {
                command.CommandText = string.Format(System.Globalization.CultureInfo.InvariantCulture, call, args.Item1, args.Item2);
                try { command.ExecuteNonQuery(); }
                catch (MySqlException) { /* refused or not found: what is checked is that nothing else happened */ }
            }
            command.CommandText = "SELECT @ss_injected";
            var injected = command.ExecuteScalar();
            Assert.Multiple(() =>
            {
                Assert.That(injected is null or DBNull, Is.True, $"{call} set a variable from the crafted name {crafted}");
                Assert.That(Convert.ToInt64(Scalar("SELECT @@GLOBAL.connect_timeout")), Is.EqualTo(timeout), $"{call} changed a global with {crafted}");
                Assert.That(Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_NAME = 'ss_injected'"), Is.Zero, $"{call} created a table with {crafted}");
            });
        }
    }

    [Test]
    public void TheTextRunningRoutines_CalledDirectly_CannotGrant()
    {
        var viaExecute = CallAsTheAccount($"CALL SchemaSmith_ExecuteOnline('{Quoted($"GRANT ALL ON *.* TO '{Account}'@'%'")}', 'OFF', 0, 0, '{MainDb}', '{Table}', @f)");
        var viaReapply = CallAsTheAccount($"CALL SchemaSmith_ReapplyPermissions('{Quoted($"GRANT ALL ON `{MainDb}`.* TO '{Account}'@'%'")}', 'table', '{Table}', 0)");
        var grants = Scalar($"SELECT COUNT(*) FROM information_schema.SCHEMA_PRIVILEGES WHERE GRANTEE = '''{Account}''@''%''' AND PRIVILEGE_TYPE IN ('ALTER', 'DROP', 'CREATE')")?.ToString();
        var global = Scalar($"SELECT COUNT(*) FROM information_schema.USER_PRIVILEGES WHERE GRANTEE = '''{Account}''@''%''' AND PRIVILEGE_TYPE <> 'USAGE'")?.ToString();

        Assert.Multiple(() =>
        {
            Assert.That(viaExecute ?? "(it ran)", Does.Contain("denied"), "ExecuteOnline granted with more than the caller's rights");
            Assert.That(viaReapply ?? "(it ran)", Does.Contain("denied"), "ReapplyPermissions granted with more than the caller's rights");
            Assert.That(global, Is.EqualTo("0"), "the account gained a server-wide right");
            Assert.That(grants, Is.EqualTo("0"), "the account gained a right on the database");
        });
    }
}
