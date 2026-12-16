// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.ServerSettings;

/// <summary>
/// A MySQL-family script that runs past Target:CommandTimeoutSeconds is stopped by killing its session from a second
/// connection. An account at its connection limit cannot open one. Then the run must still end, without hanging: a
/// statement still running past the driver's own timeout (five seconds after the limit) is cut off at the client and
/// reported as such, saying the server may have run the rest; one that finishes first runs to the end, with a warning.
/// The test creates an account, so it runs only against a throwaway container (scripts/run-server-settings-legs.sh).
/// </summary>
[NonParallelizable]
public abstract class ScriptStopWithoutASecondConnectionSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }

    private const string Account = "ss_one_connection";
    private const string AccountPassword = "One-Conn-2026x";
    private IDbConnection _admin;
    private string _db;

    private static IConfigurationRoot TestConfig => ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
    private string Setting(string key) => TestConfig[$"{ConfigPrefix}:{key}"];

    private IDbConnection Open(string database, string user = null, string password = null)
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(ConnectionString.Build(Platform, Setting("Server") ?? "127.0.0.1",
            database, user ?? Setting("User"), password ?? Setting("Password"), Setting("Port"), ConnectionString.ReadProperties(TestConfig, $"{ConfigPrefix}:ConnectionProperties")));
        connection.Open();
        return connection;
    }

    private static void Exec(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Rows() => Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM `{_db}`.later"));

    private object Scalar(string sql)
    {
        using var cmd = _admin.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    [SetUp]
    public void AnAccountWithOneConnection()
    {
        if (Environment.GetEnvironmentVariable("SCHEMASMITH_DISPOSABLE_SERVER") != "1")
            Assert.Ignore("This creates an account: run it with scripts/run-server-settings-legs.sh, never against a shared server.");
        // The account's one connection must not be held by a pooled one from an earlier test.
        MySqlConnector.MySqlConnection.ClearAllPools();
        _admin = Open(null);
        _db = $"one_conn_{Guid.NewGuid():N}"[..24];
        Exec(_admin, $"CREATE DATABASE `{_db}`");
        Exec(_admin, $"CREATE TABLE `{_db}`.later (id INT)");
        Exec(_admin, $"DROP USER IF EXISTS '{Account}'@'%'");
        Exec(_admin, $"CREATE USER '{Account}'@'%' IDENTIFIED BY '{AccountPassword}' WITH MAX_USER_CONNECTIONS 1");
        Exec(_admin, $"GRANT ALL ON `{_db}`.* TO '{Account}'@'%'");
        Exec(_admin, $"GRANT PROCESS ON *.* TO '{Account}'@'%'");
    }

    [TearDown]
    public void DropTheAccount()
    {
        if (_admin == null) return;
        MySqlConnector.MySqlConnection.ClearAllPools();
        EndTheAccountsSessions();
        Exec(_admin, $"DROP USER IF EXISTS '{Account}'@'%'");
        Exec(_admin, $"DROP DATABASE IF EXISTS `{_db}`");
        _admin.Dispose();
    }

    // A session cut off at the client runs on at the server, and holds the account's one connection until it ends.
    private void EndTheAccountsSessions()
    {
        for (var wait = Stopwatch.StartNew(); wait.Elapsed < TimeSpan.FromSeconds(60);)
        {
            using var list = _admin.CreateCommand();
            list.CommandText = $"SELECT ID FROM information_schema.PROCESSLIST WHERE USER = '{Account}'";
            var ids = new System.Collections.Generic.List<long>();
            using (var reader = list.ExecuteReader())
                while (reader.Read()) ids.Add(Convert.ToInt64(reader.GetValue(0)));
            if (ids.Count == 0) return;
            foreach (var id in ids)
            {
                try { Exec(_admin, $"KILL {id}"); }
                catch (System.Data.Common.DbException) { /* already ending */ }
            }
            System.Threading.Thread.Sleep(200);
        }
    }

    [Test]
    public void AStatementStillRunningPastTheDriversTimeout_IsCutOffAtTheClient_AndSaysSo()
    {
        const int limit = 2;
        using var connection = Open(_db, Account, AccountPassword);
        using var command = connection.CreateCommand();
        command.CommandTimeout = limit;
        var clock = Stopwatch.StartNew();

        var stopped = Assert.Throws<ScriptTimeoutException>(() => ScriptStatement.Execute(command,
            "SELECT COUNT(*) FROM information_schema.COLLATIONS a, information_schema.COLLATIONS b, information_schema.COLLATIONS c, information_schema.COLLATIONS d;\n"
            + "INSERT INTO later VALUES (1);"));

        Assert.Multiple(() =>
        {
            Assert.That(stopped!.StoppedAtTheClientOnly, Is.True, stopped.Message);
            Assert.That(stopped.Message, Does.Contain("at the client only").And.Contain(ScriptStatement.NoSecondConnection)
                .And.Contain("may have gone on to run the statements after it"));
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(60)), "the call did not end in time");
        });
    }

    [Test]
    public void AStatementThatFinishesBeforeTheDriversTimeout_RunsToTheEnd_WithAWarning()
    {
        const int limit = 2;
        using var connection = Open(_db, Account, AccountPassword);
        using var command = connection.CreateCommand();
        command.CommandTimeout = limit;
        string warning = null;

        Assert.DoesNotThrow(() => ScriptStatement.Execute(command, "DO SLEEP(4);\nINSERT INTO later VALUES (1);", w => warning = w));

        Assert.Multiple(() =>
        {
            Assert.That(warning ?? "(no warning)", Does.Contain(ScriptStatement.NoSecondConnection).And.Contain("It ran to the end"));
            Assert.That(Rows(), Is.EqualTo(1), "the script did not run to the end");
        });
    }
}

[Category("DisposableServerMySQL")]
public class MySqlScriptStopWithoutASecondConnectionTests : ScriptStopWithoutASecondConnectionSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string ConfigPrefix => "MySQL";
}

[Category("DisposableServerMariaDb")]
public class MariaDbScriptStopWithoutASecondConnectionTests : ScriptStopWithoutASecondConnectionSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string ConfigPrefix => "MariaDB";
}
