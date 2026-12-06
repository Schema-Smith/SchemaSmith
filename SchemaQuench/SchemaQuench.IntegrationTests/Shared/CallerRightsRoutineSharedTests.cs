// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using MySqlConnector;
using NUnit.Framework;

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
