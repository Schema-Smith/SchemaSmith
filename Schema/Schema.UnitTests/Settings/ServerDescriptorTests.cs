// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using NSubstitute;
using Schema.Domain;
using Schema.Domain.Settings;
using Schema.Settings;

namespace Schema.UnitTests.Settings;

[TestFixture]
public class ServerDescriptorTests
{
    private sealed class ReadOnlyVariableException() : DbException("Variable 'back_log' is a read only variable");

    private static (IDbCommand Cmd, List<string> Sql, Dictionary<string, object> Params) Recorder(Func<string, Exception> failFor = null)
    {
        var sql = new List<string>();
        var parms = new Dictionary<string, object>();
        var cmd = Substitute.For<IDbCommand>();
        cmd.Parameters.Returns(Substitute.For<IDataParameterCollection>());
        cmd.CreateParameter().Returns(_ =>
        {
            var p = Substitute.For<IDbDataParameter>();
            p.When(x => x.Value = Arg.Any<object>()).Do(ci => parms[p.ParameterName] = ci.Arg<object>());
            return p;
        });
        cmd.When(c => c.ExecuteNonQuery()).Do(_ =>
        {
            sql.Add(cmd.CommandText);
            if (failFor?.Invoke(cmd.CommandText) is { } e) throw e;
        });
        return (cmd, sql, parms);
    }

    [TestCase(Platform.SqlServer, "Configuration", typeof(SqlServerConfigurationDescriptor))]
    [TestCase(Platform.SqlServer, "TraceFlag", typeof(SqlServerTraceFlagDescriptor))]
    [TestCase(Platform.PostgreSQL, "Parameter", typeof(PostgreSqlServerParameterDescriptor))]
    [TestCase(Platform.MySQL, "Variable", typeof(MySqlVariableDescriptor))]
    [TestCase(Platform.MariaDb, "Variable", typeof(MySqlVariableDescriptor))]
    public void Factory_PicksTheServerDescriptor(Platform platform, string kind, Type expected)
    {
        Assert.That(SettingDescriptors.For(platform, SettingScope.Server, kind, 16), Is.InstanceOf(expected));
    }

    // TargetVersionDetector's comparable is the major on SQL Server and PostgreSQL, and major * 100 + minor on the MySQL family.
    [TestCase(Platform.SqlServer, 16, 16)]
    [TestCase(Platform.PostgreSQL, 12, 12)]
    [TestCase(Platform.MySQL, 807, 8)]
    [TestCase(Platform.MySQL, 507, 5)]
    [TestCase(Platform.MariaDb, 1104, 11)]
    public void MajorVersion_FromTheDetectorsComparable(Platform platform, int comparable, int major)
    {
        Assert.That(SettingDescriptors.MajorVersion(platform, comparable), Is.EqualTo(major));
    }

    [Test]
    public void SqlServerConfiguration_PassesNameAndValueAsParameters_AndRestoresAdvancedOptions()
    {
        var (cmd, sql, parms) = Recorder();

        new SqlServerConfigurationDescriptor().Apply(cmd, "cost threshold for parallelism", "50", null);

        Assert.Multiple(() =>
        {
            Assert.That(sql, Has.Count.EqualTo(1));
            Assert.That(sql[0], Does.Contain("EXEC sp_configure @name, @value; RECONFIGURE;"));
            Assert.That(sql[0], Does.Contain("EXEC sp_configure 'show advanced options', 0; RECONFIGURE;"), "advanced options are put back off");
            Assert.That(sql[0], Does.Contain("BEGIN CATCH"), "even when the change fails");
            Assert.That(parms["@name"], Is.EqualTo("cost threshold for parallelism"));
            Assert.That(parms["@value"], Is.EqualTo(50));
        });
    }

    // THROW arrived in SQL Server 2012; the floor is 2008.
    [Test]
    public void SqlServerConfiguration_ReRaisesWithoutThrow()
    {
        var (cmd, sql, _) = Recorder();
        new SqlServerConfigurationDescriptor().Apply(cmd, "cost threshold for parallelism", "50", null);
        Assert.That(sql[0], Does.Not.Contain("THROW").And.Contain("RAISERROR"));
    }

    [TestCase("STRICT_TRANS_TABLES,NO_ZERO_DATE", "NO_ZERO_DATE,STRICT_TRANS_TABLES", true)]
    [TestCase("STRICT_TRANS_TABLES", "STRICT_TRANS_TABLES,NO_ZERO_DATE", false)]
    // optimizer_switch takes flag=value pairs and SET merges them into the rest: the declared flags are what must hold.
    [TestCase("index_merge=off", "index_merge=off,index_merge_union=on,mrr=on", true)]
    [TestCase("mrr=on, index_merge=off", "index_merge=off,index_merge_union=on,mrr=on", true)]
    [TestCase("index_merge=off", "index_merge=on,index_merge_union=on,mrr=on", false)]
    [TestCase("no_such_flag=on", "index_merge=on,mrr=on", false)]
    public void MySqlVariable_AListComparesAsASet(string declared, string current, bool equal)
    {
        Assert.That(new MySqlVariableDescriptor(Platform.MySQL, 8).Equivalent(declared, new SettingReading(true, current, current, false, null)), Is.EqualTo(equal));
    }

    // A name with no default read as default whatever its value, so ShouldCast:ServerSettings never captured a changed
    // min server memory or backup compression algorithm. The defaults are what a fresh server of each version reports.
    [TestCase(16, "min server memory (MB)", "0")]
    [TestCase(16, "backup compression algorithm", "0")]
    [TestCase(15, "ADR cleaner retry timeout (min)", "120")]
    [TestCase(16, "ADR cleaner retry timeout (min)", "15")]
    [TestCase(17, "ADR cleaner retry timeout (min)", "15")]
    public void SqlServerConfiguration_KnowsTheFreshServerDefault(int major, string name, string expected) =>
        Assert.That(new SqlServerConfigurationDescriptor(major).DefaultFor(name), Is.EqualTo(expected));

    [Test]
    public void SqlServerConfiguration_AValueBeyondInt_IsRefusedByTheScriptAsByTheDeploy()
    {
        var cmd = Substitute.For<IDbCommand>();
        var d = new SqlServerConfigurationDescriptor();
        Assert.Multiple(() =>
        {
            Assert.That(() => d.RenderScript("max server memory (MB)", "3000000000", null), Throws.InstanceOf<SettingValueException>(),
                "sp_configure takes an int, so the script must refuse what the deploy refuses");
            Assert.That(() => d.Apply(cmd, "max server memory (MB)", "3000000000", null), Throws.InstanceOf<SettingValueException>());
        });
    }

    [Test]
    public void SqlServerConfiguration_RefusesANonNumber()
    {
        var (cmd, sql, _) = Recorder();
        Assert.That(() => new SqlServerConfigurationDescriptor().Apply(cmd, "max degree of parallelism", "eight", null), Throws.InstanceOf<SettingValueException>());
        Assert.That(sql, Is.Empty);
    }

    [TestCase("ON", "DBCC TRACEON(1117, -1)")]
    [TestCase("off", "DBCC TRACEOFF(1117, -1)")]
    [TestCase("1", "DBCC TRACEON(1117, -1)")]
    public void SqlServerTraceFlag_TurnsTheFlagOnOrOffGlobally(string value, string expected)
    {
        var (cmd, sql, _) = Recorder();
        new SqlServerTraceFlagDescriptor().Apply(cmd, "1117", value, null);
        Assert.That(sql, Is.EqualTo(new[] { expected }));
    }

    [Test]
    public void SqlServerTraceFlag_DoesNotSurviveARestart_AndSaysHowToKeepIt()
    {
        var descriptor = new SqlServerTraceFlagDescriptor();
        Assert.That(descriptor.PersistsAcrossRestart, Is.False);
        Assert.That(descriptor.RevertAdvice("1117"), Is.EqualTo("add -T1117 to the startup parameters to keep it"));
    }

    [Test]
    public void SqlServerTraceFlag_ANameThatIsNotANumber_IsNotRead()
    {
        var reading = new SqlServerTraceFlagDescriptor().Read(Substitute.For<IDbCommand>(), "abc", null);
        Assert.That(reading.UnfixableReason, Is.EqualTo("a trace flag is named by its number"));
    }

    // hosts_file arrived in PostgreSQL 19.
    [TestCase("hba_file")]
    [TestCase("ident_file")]
    [TestCase("hosts_file")]
    public void PostgreSqlServerParameter_AConfigurationFilesPath_NamesTheMachine(string name) =>
        Assert.That(PostgreSqlServerParameterDescriptor.MachineIdentity, Does.Contain(name));

    [Test]
    public void PostgreSqlServerParameter_AltersTheSystem_AndReloads()
    {
        var (cmd, sql, _) = Recorder();
        new PostgreSqlServerParameterDescriptor().Apply(cmd, "log_min_duration_statement", "250ms", null);
        Assert.That(sql, Is.EqualTo(new[] { "ALTER SYSTEM SET \"log_min_duration_statement\" = '250ms'", "SELECT pg_reload_conf()" }));
    }

    [TestCase(8, "SET PERSIST max_connections = 180", true)]
    [TestCase(5, "SET GLOBAL max_connections = 180", false)]
    public void MySqlVariable_PersistsWhereTheServerCan(int major, string expected, bool persists)
    {
        var (cmd, sql, _) = Recorder();
        var descriptor = new MySqlVariableDescriptor(Platform.MySQL, major);
        descriptor.Apply(cmd, "max_connections", "180", null);
        Assert.That(sql, Is.EqualTo(new[] { expected }));
        Assert.That(descriptor.PersistsAcrossRestart, Is.EqualTo(persists));
    }

    [Test]
    public void MariaDb_NeverPersists()
    {
        var (cmd, sql, _) = Recorder();
        var descriptor = new MySqlVariableDescriptor(Platform.MariaDb, 11);
        descriptor.Apply(cmd, "max_connections", "180", null);
        Assert.That(sql, Is.EqualTo(new[] { "SET GLOBAL max_connections = 180" }));
        Assert.That(descriptor.PersistsAcrossRestart, Is.False);
    }

    [TestCase("ON", "SET GLOBAL slow_query_log = ON")]
    [TestCase("utf8mb4_bin", "SET GLOBAL collation_server = 'utf8mb4_bin'")]
    [TestCase("a'b\\c", "SET GLOBAL collation_server = 'a''b\\\\c'")]
    public void MySqlVariable_ValueShapes(string value, string expected)
    {
        var (cmd, sql, _) = Recorder();
        var name = value == "ON" ? "slow_query_log" : "collation_server";
        new MySqlVariableDescriptor(Platform.MariaDb, 10).Apply(cmd, name, value, null);
        Assert.That(sql, Is.EqualTo(new[] { expected }));
    }

    [Test]
    public void MySql8_AReadOnlyVariable_IsPersistedForTheNextStart()
    {
        var (cmd, sql, _) = Recorder(text => text.StartsWith("SET PERSIST ") ? new ReadOnlyVariableException() : null);
        new MySqlVariableDescriptor(Platform.MySQL, 8).Apply(cmd, "back_log", "100", null);
        Assert.That(sql, Is.EqualTo(new[] { "SET PERSIST back_log = 100", "SET PERSIST_ONLY back_log = 100" }));
    }

    [Test]
    public void MariaDb_AReadOnlyVariable_CannotBeFixedHere()
    {
        var (cmd, _, _) = Recorder(_ => new ReadOnlyVariableException());
        Assert.That(() => new MySqlVariableDescriptor(Platform.MariaDb, 11).Apply(cmd, "back_log", "100", null),
            Throws.InstanceOf<SettingUnfixableException>().With.Message.EqualTo("read-only variable; set it in the server's option file"));
    }

    // Measured on 8.0, 8.4 and 9.7: a start keeps these at another value than the one persisted, so a restart ends nothing.
    [TestCase("back_log", "100", "151", "COMPILED", true)]
    [TestCase("back_log", "100", "80", "PERSISTED", true, Description = "changed again since the server started from the last value")]
    [TestCase("back_log", "100", "100", "PERSISTED", false)]
    [TestCase("innodb_buffer_pool_chunk_size", "1500000", "134217728", "COMPILED", true)]
    [TestCase("innodb_buffer_pool_chunk_size", "1500000", "1048576", "PERSISTED", false)]
    [TestCase("Thread_Stack", "1048577", "1048576", "PERSISTED", false)]
    [TestCase("back_log", null, "80", "COMPILED", false)]
    public void MySqlVariable_WaitsOnlyWhereARestartAppliesTheValue(string name, string persisted, string running, string source, bool waits)
    {
        Assert.That(MySqlVariableDescriptor.RestartWouldApply(name, persisted, running, source), Is.EqualTo(waits));
    }

    [Test]
    public void MySqlVariable_ANameThatIsNotAVariableName_IsNotSpliced()
    {
        var (cmd, sql, _) = Recorder();
        Assert.That(() => new MySqlVariableDescriptor(Platform.MySQL, 8).Apply(cmd, "x; DROP", "1", null), Throws.InstanceOf<SettingValueException>());
        Assert.That(sql, Is.Empty);
    }

    // MySQL 8 persists a read-only variable for the next start, so nothing keeps it from being fixed there.
    [TestCase(Platform.MariaDb, 11, "YES", true)]
    [TestCase(Platform.MariaDb, 11, "NO", false)]
    [TestCase(Platform.MySQL, 8, "YES", false)]
    public void AReadOnlyVariable_SaysWhyItCannotBeFixed_BeforeAnythingIsSent(Platform platform, int major, string readOnly, bool refused)
    {
        var (cmd, sql, _) = Recorder();
        cmd.ExecuteReader().Returns(_ => Reader(cmd.CommandText.Contains("SYSTEM_VARIABLES") ? [[readOnly]] : cmd.CommandText.StartsWith("SHOW") ? [["back_log", "80"]] : []));

        var reading = new MySqlVariableDescriptor(platform, major).Read(cmd, "back_log", null);

        Assert.Multiple(() =>
        {
            Assert.That(reading.FixRefusal, Is.EqualTo(refused ? "read-only variable; set it in the server's option file" : null));
            Assert.That((reading.Exists, reading.Configured, reading.UnfixableReason), Is.EqualTo((true, "80", (string)null)));
            Assert.That(sql, Is.Empty);
        });
    }

    // What the servers themselves report, measured: MySQL 8.4 gives COMPILED for these two whatever set them, a persisted value
    // after a restart included, and MariaDB 11.4 gives COMPILE-TIME with the value that was set as the default.
    private static CapturedSetting CapturedVariable(Platform platform, string version, string[] row)
    {
        var cmd = Substitute.For<IDbCommand>();
        cmd.ExecuteReader().Returns(_ => Reader(cmd.CommandText.Contains("VERSION()") ? [[version]] : [row]));
        return new MySqlVariableDescriptor(platform, int.Parse(version.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture)).Enumerate(cmd, null).Single();
    }

    [TestCase("back_log", "80", "COMPILED", "100", "100", false, TestName = "MySql8Variable_PersistedOnly_IsCapturedAtItsNewValue")]
    [TestCase("innodb_buffer_pool_chunk_size", "2097152", "COMPILED", "1500000", "1500000", false, TestName = "MySql8Variable_PersistedAndAdjusted_IsCapturedAsDeclared")]
    [TestCase("sort_buffer_size", "300000", "DYNAMIC", "300000", "300000", false, TestName = "MySql8Variable_PersistedInThisRun_IsCaptured")]
    [TestCase("character_set_server", "latin2", "COMPILED", "latin2", "latin2", false, TestName = "MySql8Variable_CharacterSetPersisted_IsCaptured")]
    [TestCase("character_set_server", "latin2", "COMPILED", null, "latin2", false, TestName = "MySql8Variable_CharacterSetFromAnOptionFile_IsCaptured")]
    [TestCase("collation_server", "latin2_general_ci", "COMPILED", null, "latin2_general_ci", false, TestName = "MySql8Variable_CollationFromAnOptionFile_IsCaptured")]
    [TestCase("character_set_server", "utf8mb4", "COMPILED", null, "utf8mb4", true, TestName = "MySql8Variable_TheBuildsCharacterSet_IsADefault")]
    [TestCase("collation_server", "utf8mb4_0900_ai_ci", "COMPILED", null, "utf8mb4_0900_ai_ci", true, TestName = "MySql8Variable_TheBuildsCollation_IsADefault")]
    [TestCase("back_log", "80", "COMPILED", null, "80", true, TestName = "MySql8Variable_NobodySet_IsADefault")]
    public void MySql8Variable_IsAChoiceWhenItWasPersisted_OrDiffersFromTheBuild(string name, string running, string source, string persisted, string value, bool isDefault)
    {
        var captured = CapturedVariable(Platform.MySQL, "8.4.13", [name, running, source, persisted]);

        Assert.That((captured.Value, captured.IsDefault), Is.EqualTo((value, isDefault)));
    }

    [TestCase("11.4.14-MariaDB-ubu2404", "character_set_server", "latin2", false)]
    [TestCase("11.4.14-MariaDB-ubu2404", "character_set_server", "utf8mb4", false)]
    [TestCase("11.4.14-MariaDB-ubu2404", "character_set_server", "latin1", true)]
    [TestCase("10.6.28-MariaDB-ubu2204", "collation_server", "utf8mb4_general_ci", false)]
    [TestCase("10.2.44-MariaDB", "collation_server", "latin1_swedish_ci", true)]
    [TestCase("11.8.10-MariaDB", "character_set_server", "utf8mb4", true)]
    [TestCase("13.1.2-MariaDB", "collation_server", "utf8mb4_uca1400_ai_ci", true)]
    [TestCase("13.1.2-MariaDB", "character_set_server", "latin1", false)]
    [TestCase("11.6.2-MariaDB", "character_set_server", "latin2", true)]
    [TestCase("14.0.1-MariaDB", "character_set_server", "latin2", true)]
    [TestCase("11.4.14-MariaDB-ubu2404", "innodb_open_files", "2000", true)]
    public void MariaDbCharacterSet_IsAChoiceWhenItDiffersFromTheBuild_AndIsLeftOutWhereTheBuildIsNotKnown(string version, string name, string value, bool isDefault)
    {
        Assert.That(CapturedVariable(Platform.MariaDb, version, [name, value, value, "COMPILE-TIME"]).IsDefault, Is.EqualTo(isDefault));
    }

    [TestCase(Platform.MariaDb, "14.0.1-MariaDB", true)]
    [TestCase(Platform.MariaDb, "11.6.2-MariaDB", true)]
    [TestCase(Platform.MySQL, "27.1.0", true)]
    [TestCase(Platform.MySQL, "8.4.13", false)]
    [TestCase(Platform.MySQL, "5.7.44", false)]
    [TestCase(Platform.MariaDb, "10.2.13-MariaDB", false)]
    public void AServerWhoseBuildIsNotKnown_IsNamed_WithTheAllowlist(Platform platform, string version, bool named)
    {
        Assert.That(BuiltInCharacterSet.NoteOnAnUnknownBuild(platform, version), named ? Does.Contain(version).And.Contain("ShouldCast:SettingsAllowlist") : Is.Null);
    }

    // A version CI tests and the table does not know is a server whose two values extraction silently leaves out.
    [TestCase(Platform.MySQL, "mysql")]
    [TestCase(Platform.MariaDb, "mariadb")]
    public void TheBuildsCharacterSet_IsKnownForEveryVersionCiTests(Platform platform, string engine)
    {
        var (exit, output) = CiTestedPathsTests.Python(System.IO.Path.Join(RepoSources.Root, "scripts", "ci_matrix.py"), engine);
        Assert.That(exit, Is.EqualTo(0), output);
        var versions = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t')[1]).Where(v => !v.StartsWith("5.", StringComparison.Ordinal)).ToList();

        Assert.That(versions, Is.Not.Empty);
        Assert.That(versions.Where(v => BuiltInCharacterSet.Of(platform, v.Contains('.') ? v : v + ".0") == null), Is.Empty,
            "add a row to BuiltInCharacterSet with what `mysqld --no-defaults --verbose --help` prints on that version");
    }

    // The lines are what a PostgreSQL 17 server reported: a value waiting for a restart carries the same error as an invalid
    // one, and only pending_restart tells them apart.
    private const string NotApplied = "setting could not be applied";

    private static CapturedSetting Captured(string[] parameter, params string[][] fileLines)
    {
        var cmd = Substitute.For<IDbCommand>();
        cmd.ExecuteReader().Returns(_ => Reader(cmd.CommandText.Contains("pg_file_settings") ? fileLines : [parameter]));
        return new PostgreSqlServerParameterDescriptor().Enumerate(cmd, null).Single();
    }

    private static IDataReader Reader(string[][] rows)
    {
        var table = new DataTable();
        foreach (var i in Enumerable.Range(0, rows.Length == 0 ? 1 : rows[0].Length)) table.Columns.Add($"c{i}", typeof(string));
        foreach (var row in rows) table.Rows.Add(row.Cast<object>().ToArray());
        return table.CreateDataReader();
    }

    private static string[] MaxConnections(string running, bool waiting) =>
        ["max_connections", running, "configuration file", "100", null, waiting ? "1" : "0", "integer", "1", "262143", null];

    [Test]
    public void AParameterWaitingForARestart_IsCapturedAtItsNewValue_NotAtTheOneBeforeIt()
    {
        var captured = Captured(MaxConnections("110", true), ["max_connections", "150", NotApplied], ["max_connections", "110", null]);

        Assert.That((captured.Value, captured.IsDefault), Is.EqualTo(("150", false)));
    }

    [Test]
    public void AParameterWaitingToGoBack_IsCapturedAtWhatItGoesBackTo([Values] bool toAFile)
    {
        var captured = toAFile ? Captured(MaxConnections("150", true), ["max_connections", "120", NotApplied]) : Captured(MaxConnections("150", true));

        Assert.That((captured.Value, captured.IsDefault), Is.EqualTo((toAFile ? "120" : "100", !toAFile)));
    }

    // The server would not start with it, so it is not a value to deploy elsewhere.
    [TestCase("abc", false)]
    [TestCase("abc", true)]
    [TestCase("9999999", true)]
    [TestCase("0", true)]
    public void AnInvalidLine_IsPassedOver_AlsoWhileAValidOneWaits(string invalid, bool waiting)
    {
        var captured = Captured(MaxConnections("110", waiting), ["max_connections", invalid, NotApplied], ["max_connections", "150", null]);

        Assert.That(captured.Value, Is.EqualTo("150"));
    }

    [TestCase("bool", null, "maybe", "on", "on")]
    [TestCase("bool", null, "TRUE", "off", "TRUE")]
    [TestCase("bool", null, "o", "off", "off")]
    [TestCase("enum", "minimal,replica,logical", "most", "replica", "replica")]
    [TestCase("enum", "minimal,replica,logical", "Logical", "replica", "Logical")]
    [TestCase("string", null, "pg_stat_statements", "", "pg_stat_statements")]
    public void AWaitingLine_CountsWhenTheParameterCanHoldIt(string type, string values, string last, string before, string expected)
    {
        var captured = Captured(["p", "x", "configuration file", "y", null, "1", type, null, null, values], ["p", last, NotApplied], ["p", before, null]);

        Assert.That(captured.Value, Is.EqualTo(expected));
    }

    // A text can always be held, so only the server's word that nothing waits tells a refused one apart.
    [Test]
    public void ATextTheServerRefused_IsPassedOver()
    {
        var captured = Captured(["log_filename", "a.log", "configuration file", "b.log", null, "0", "string", null, null, null], ["log_filename", "refused", NotApplied], ["log_filename", "a.log", null]);

        Assert.That(captured.Value, Is.EqualTo("a.log"));
    }

    // The limits are in the parameter's own unit, 8 kB here.
    [TestCase("1GB", "1GB")]
    [TestCase("64kB", "128MB")]
    public void AWaitingQuantity_IsMeasuredInItsUnit(string last, string expected)
    {
        var captured = Captured(["shared_buffers", "16384", "configuration file", "16384", "8kB", "1", "integer", "16", "1073741823", null],
            ["shared_buffers", last, NotApplied], ["shared_buffers", "128MB", null]);

        Assert.That(captured.Value, Is.EqualTo(expected));
    }
}
