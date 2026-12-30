// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.ServerSettings;

[Category("DisposableServerSqlServer")]
[TestFixture]
public class SqlServerServerSettingsTests : ServerSettingsSharedTests
{
    private readonly Dictionary<string, string> _defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cost threshold for parallelism"] = "5",
        ["user connections"] = "0"
    };

    protected override Platform Platform => Platform.SqlServer;
    protected override string ConfigPrefix => "SqlServer";
    protected override string Kind => "Configuration";
    protected override string DynamicName => "cost threshold for parallelism";
    protected override string DynamicValue => "50";
    protected override string OutOfRangeValue => "40000";
    protected override (string Name, string Value)? PendingRestart => ("user connections", "500");

    // The server runs this one as 16 when it is configured as 0, for good: no restart is waited for.
    [Test]
    public void AnOptionTheServerRunsAtItsOwnValue_IsNotWaitingForARestart()
    {
        const string name = "min server memory (MB)";
        try
        {
            RunDeclared(name, "1024");
            var back = RunDeclared(name, "0");
            Assert.That(Scalar($"SELECT CAST(value_in_use AS INT) FROM sys.configurations WHERE name = '{name}'"), Is.EqualTo(16), "setup: not the value configured");
            var again = RunDeclared(name, "0");

            Assert.That(back, Is.EqualTo(new[] { $"Configuration {name} changed" }), Lines);
            Assert.That(again, Is.Empty, Lines);
        }
        finally
        {
            Exec($"EXEC sp_configure 'show advanced options', 1; RECONFIGURE; EXEC sp_configure '{name}', 0; RECONFIGURE; EXEC sp_configure 'show advanced options', 0; RECONFIGURE");
        }
    }

    protected override string ReadValue(string name) =>
        Scalar($"SELECT CAST(value AS NVARCHAR(100)) FROM sys.configurations WHERE name = '{name}'")?.ToString();

    protected override void ResetSetting(string name) => Exec($"""
        EXEC sp_configure 'show advanced options', 1; RECONFIGURE;
        EXEC sp_configure '{name}', {_defaults[name]}; RECONFIGURE;
        """);
}

[Category("DisposableServerPostgreSQL")]
[TestFixture]
public class PostgreSqlServerSettingsTests : ServerSettingsSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string Kind => "Parameter";
    protected override string DynamicName => "log_min_duration_statement";
    protected override string DynamicValue => "250";
    protected override string OutOfRangeValue => "-2";
    protected override (string Name, string Value)? PendingRestart => ("max_connections", "120");

    // What the server will use: the value written by ALTER SYSTEM once reloaded, the setting otherwise.
    protected override string ReadValue(string name) => Scalar($"SELECT setting FROM pg_settings WHERE name = '{name}'")?.ToString();

    protected override string ReadValueAfterRestart(string name) =>
        Scalar($"SELECT setting FROM pg_file_settings WHERE name = '{name}' ORDER BY seqno DESC LIMIT 1")?.ToString();

    protected override void ResetSetting(string name)
    {
        Exec($"ALTER SYSTEM RESET {name}");
        Exec("SELECT pg_reload_conf()");
    }

    // The old line of postgresql.conf is the last one without an error while the new value waits, so the old one was captured.
    [Test]
    public void AValueWaitingForARestart_IsWhatExtractionCaptures()
    {
        Exec("COPY (SELECT 'max_connections = 110 # waiting test') TO PROGRAM 'cat >> \"$PGDATA/postgresql.conf\"'");
        try
        {
            Exec("ALTER SYSTEM SET max_connections = 120");
            Exec("SELECT pg_reload_conf()");
            Assert.That(() => Scalar("SELECT pending_restart::text FROM pg_settings WHERE name = 'max_connections'"), Is.EqualTo("true").After(3000, 100));
            Assert.That(Captured("max_connections"), Is.EqualTo("120"), "set with ALTER SYSTEM");

            Exec("ALTER SYSTEM RESET max_connections");
            Exec("SELECT pg_reload_conf()");
            Assert.That(() => Captured("max_connections"), Is.EqualTo("110").After(3000, 100), "back to postgresql.conf");
        }
        finally
        {
            Exec("COPY (SELECT 1) TO PROGRAM 'sed -i \"/# waiting test/d\" \"$PGDATA/postgresql.conf\"'");
        }
    }

    // A login with its own value (ALTER ROLE) sees that value, not the server's; the step must compare and fix the server's.
    [Test]
    public void ALoginsOwnValue_DoesNotHideTheServers()
    {
        Exec("ALTER ROLE CURRENT_USER SET log_min_duration_statement = 1000");
        try
        {
            var first = RunDeclared(DynamicName, DynamicValue);
            var second = RunDeclared(DynamicName, DynamicValue);

            Assert.That(first, Is.EqualTo(new[] { $"{Kind} {DynamicName} changed" }));
            Assert.That(second, Is.Empty, "the server's value now matches, whatever the login's own is");
        }
        finally
        {
            Exec("ALTER ROLE CURRENT_USER RESET log_min_duration_statement");
        }
    }
}

[Category("DisposableServerMySQL")]
[TestFixture]
public class MySqlServerSettingsTests : ServerSettingsSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string ConfigPrefix => "MySQL";
    protected override string Kind => "Variable";
    protected override string DynamicName => "max_connections";
    protected override string DynamicValue => "180";
    protected override string OutOfRangeValue => "0";
    // MySQL 5.7 has only SET GLOBAL: no persisted value, so nothing waits for a restart and a fix is lost at one.
    private bool? _persists;
    private bool Persists => _persists ??= !Scalar("SELECT VERSION()").ToString()!.StartsWith("5.", StringComparison.Ordinal);

    protected override (string Name, string Value)? PendingRestart => Persists ? ("back_log", "100") : null;
    protected override bool FixPersists => Persists;
    protected override string[] ReadOnlyNames => ["lower_case_table_names", "log_bin"];

    protected override string ReadValue(string name) => Scalar($"SELECT @@GLOBAL.{name}")?.ToString();

    protected override string ReadValueAfterRestart(string name) =>
        Scalar($"SELECT VARIABLE_VALUE FROM performance_schema.persisted_variables WHERE VARIABLE_NAME = '{name}'")?.ToString();

    protected override void ResetSetting(string name)
    {
        if (Persists) Exec($"RESET PERSIST IF EXISTS {name}");
        if (name == "max_connections") Exec("SET GLOBAL max_connections = 151");
    }

    // Until a restart the server names the source of the value that is being replaced, so neither was taken for a choice.
    [TestCase("back_log", "100", "PERSIST_ONLY")]
    [TestCase("character_set_server", "latin2", "PERSIST_ONLY")]
    [TestCase("sort_buffer_size", "300000", "PERSIST")]
    public void APersistedVariable_IsCaptured_BeforeTheServerRestarts(string name, string value, string how)
    {
        if (!Persists) Assert.Ignore("MySQL 5.7 persists no variable.");
        try
        {
            Exec($"SET {how} {name} = {(char.IsDigit(value[0]) ? value : $"'{value}'")}");
            Assert.That(CapturedAsAChoice(name), Is.EqualTo(value));
        }
        finally
        {
            Exec($"RESET PERSIST IF EXISTS {name}");
            if (how == "PERSIST") Exec($"SET GLOBAL {name} = DEFAULT");
        }

        Assert.That(CapturedAsAChoice(name), Is.Null, "nothing sets it now");
    }

    // The server rounds the buffer pool up to a whole number of chunks (128 MB by default) without an error: the run says
    // what it holds, so the package can declare that. Enforced, it still stops the deploy: the server does not hold what the
    // package says. On MySQL 5.7 the resize lands a moment after the SET, which the step waits for.
    [Test]
    public void ABufferPoolSizeTheServerRounds_IsNamed_AndStopsTheDeploy()
    {
        try
        {
            var stop = Assert.Throws<RunFailedException>(() => RunDeclared("innodb_buffer_pool_size", "200000000"));

            Assert.That(stop!.Message, Does.EndWith(
                "Variable 'innodb_buffer_pool_size' cannot be fixed on this server: the server set 268435456 instead of 200000000; declare 268435456 to match it"), Lines);
        }
        finally
        {
            ResetSetting("innodb_buffer_pool_size");
            Exec("SET GLOBAL innodb_buffer_pool_size = 134217728");
        }
    }
}

[Category("DisposableServerMariaDb")]
[TestFixture]
public class MariaDbServerSettingsTests : ServerSettingsSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string ConfigPrefix => "MariaDB";
    protected override string Kind => "Variable";
    protected override string DynamicName => "max_connections";
    protected override string DynamicValue => "180";
    protected override string OutOfRangeValue => "0";
    protected override (string Name, string Value)? PendingRestart => null;
    protected override string[] ReadOnlyNames => ["lower_case_table_names", "aria_used_for_temp_tables"];

    protected override string ReadValue(string name) => Scalar($"SELECT @@GLOBAL.{name}")?.ToString();
    protected override void ResetSetting(string name) => Exec("SET GLOBAL max_connections = 151");

    // The preview said the value would change, and the deploy then said it could not.
    [Test]
    public void AReadOnlyVariable_ReadsTheSameInAPreviewAsInADeploy([Values] bool whatIf)
    {
        var before = ReadValue("back_log");

        var rows = Run(Declare("back_log", "123", fix: true, "Warn"), whatIf: whatIf);

        Assert.Multiple(() =>
        {
            Assert.That(rows, Is.EqualTo(new[] { "Variable back_log unfixable" }), Lines);
            Assert.That(Lines, Does.Contain("cannot be fixed on this server: read-only variable; set it in the server's option file"));
            Assert.That(ReadValue("back_log"), Is.EqualTo(before));
        });
    }

    // SET GLOBAL is all MariaDB has: the change is in effect now and lost at the next restart, which the run says.
    protected override bool FixPersists => false;
}
