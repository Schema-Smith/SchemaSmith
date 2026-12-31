// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace DataTongs.IntegrationTests.Shared;

/// <summary>
/// #1109: a table another session's DDL holds while DataTongs reads its columns. MySQL 5.7 and MariaDB then answer without
/// columns and without an error, and if the hold ended before the rows were read, a good data file was overwritten with
/// empty rows, at exit code 0.
/// </summary>
[NonParallelizable]
public abstract class HeldTableSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }
    protected abstract string Database { get; }
    protected abstract string DatabaseConnectionString { get; }

    private const string Busy = "dt_busy", Other = "dt_busy_other";

    [Test]
    public void ATableHeldWhileItsColumnsAreRead_LeavesAGoodDataFile([Values] bool inTemplate)
    {
        var root = Path.Join(Path.GetTempPath(), $"Held_{Guid.NewGuid():N}");
        var template = Path.Join(root, "Templates", "Main");
        Directory.CreateDirectory(Path.Join(template, "data"));
        using var connection = Open();
        try
        {
            DropTables(connection);
            foreach (var table in new[] { Busy, Other })
                Exec(connection, $"CREATE TABLE {table} (id INT NOT NULL AUTO_INCREMENT PRIMARY KEY, note VARCHAR(20) NULL)");
            Exec(connection, $"INSERT INTO {Busy} (note) VALUES ('one'), ('two')");
            if (inTemplate)
            {
                File.WriteAllText(Path.Join(root, "Product.json"), "{ \"Name\": \"Held\", \"Platform\": \"" + Platform + "\", \"TemplateOrder\": [ \"Main\" ] }");
                File.WriteAllText(Path.Join(template, "Template.json"), "{ \"Name\": \"Main\" }");
            }
            WriteSettings(template);
            var (firstExit, firstOutput) = Run(template);
            var before = FilesOf(template);
            Assert.That(before.Data, Does.Contain("two"), $"exit {firstExit}: {firstOutput}");

            var (exitCode, output, columnsWaited, rowsWaited) = RunWhileHeld(connection, template);

            var after = FilesOf(template);
            TestContext.Out.WriteLine($"exit {exitCode}, seen waiting on the hold: the read of the columns {columnsWaited}, of the rows {rowsWaited}\n{output}");
            Assert.That(columnsWaited || rowsWaited, Is.True, $"nothing was measured: DataTongs ended before it read the columns of the held table: {output}");
            Assert.Multiple(() =>
            {
                Assert.That(after.Data, Is.EqualTo(before.Data), "the data file");
                Assert.That(after.Script, Is.EqualTo(before.Script), "the merge script");
                if (rowsWaited) return;   // the columns were read, and the rows once the hold had ended
                Assert.That(exitCode, Is.EqualTo(2), "a table that could not be read fails the run");
                Assert.That(output, Does.Contain("Another session holds the table").And.Contain("Source:LockTimeoutSeconds"));
            });
        }
        finally
        {
            DropTables(connection);
            Directory.Delete(root, true);
        }
    }

    // One session locks the other table and a RENAME of both waits on it, holding the table DataTongs reads. The hold ends when
    // the read of the rows waits on it, or when DataTongs has given up.
    private (int ExitCode, string Output, bool ColumnsWaited, bool RowsWaited) RunWhileHeld(IDbConnection watcher, string template)
    {
        using var locker = Open();
        using var renamer = Open();
        Exec(locker, $"LOCK TABLES {Other} WRITE");
        var rename = Task.Run(() => Exec(renamer, $"RENAME TABLE {Busy} TO {Busy}_old, {Other} TO {Busy}_new, {Busy}_old TO {Busy}"));
        bool columnsWaited = false, rowsWaited = false;
        try
        {
            Assert.That(() => Waiting(watcher, "RENAME TABLE%"), Is.True.After(30_000, 100), "the RENAME never waited, so nothing was held");
            var run = Task.Run(() => Run(template));
            while (!run.Wait(50))
            {
                columnsWaited |= Waiting(watcher, "%DtPrecision%");
                if (rowsWaited || !Waiting(watcher, "%row_json%")) continue;
                rowsWaited = true;
                Exec(locker, "UNLOCK TABLES");
            }
            return (run.Result.ExitCode, run.Result.Output, columnsWaited, rowsWaited);
        }
        finally
        {
            Exec(locker, "UNLOCK TABLES");
            rename.Wait(TimeSpan.FromSeconds(30));
        }
    }

    private static bool Waiting(IDbConnection connection, string statement)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE STATE LIKE 'Waiting for table%' AND DB = DATABASE() AND ID <> CONNECTION_ID() AND TRIM(LEADING '\n' FROM REPLACE(INFO, '\r', '')) LIKE '{statement}'";
        return Convert.ToInt32(command.ExecuteScalar()) > 0;
    }

    private static (string Data, string Script) FilesOf(string template)
    {
        var data = Directory.GetFiles(Path.Join(template, "data"), $"*{Busy}.tabledata").Single();
        var script = Directory.GetFiles(Path.Join(template, "data"), "Populate *.sql").SingleOrDefault();
        return (File.ReadAllText(data), script == null ? null : File.ReadAllText(script));
    }

    private static void DropTables(IDbConnection connection)
    {
        foreach (var table in new[] { Busy, Other, Busy + "_old", Busy + "_new" }) Exec(connection, $"DROP TABLE IF EXISTS {table}");
    }

    private void WriteSettings(string template)
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var settings = JObject.Parse(File.ReadAllText(Path.Join(AppContext.BaseDirectory, "DataTongs.settings.json")));
        var source = (JObject)settings["Source"]!;
        source["Platform"] = Platform.ToString();
        source["Server"] = config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1";
        source["Port"] = config[$"{ConfigPrefix}:Port"];
        source["User"] = config[$"{ConfigPrefix}:User"];
        source["Password"] = config[$"{ConfigPrefix}:Password"];
        source["Database"] = Database;
        source["LockTimeoutSeconds"] = 4;
        foreach (var property in ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"))
            source["ConnectionProperties"]![property.Key] = property.Value;
        settings["ContentPath"] = Path.Join(template, "data");
        settings["ScriptPath"] = Path.Join(template, "data");
        // Without KeyColumns the read of the key comes back empty first, and the run stops there.
        settings["Tables"] = new JArray(new JObject { ["Name"] = Busy, ["KeyColumns"] = "id" });
        File.WriteAllText(Path.Join(template, "DataTongs.settings.json"), settings.ToString());
    }

    private static (int ExitCode, string Output) Run(string workDir)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workDir
        };
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("SmithySettings_", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);
        start.ArgumentList.Add(Path.Join(AppContext.BaseDirectory, "DataTongs.dll"));
        start.ArgumentList.Add($"--LogPath:{Path.Join(workDir, "logs")}");

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(120_000))
        {
            process.Kill(true);
            Assert.Fail("DataTongs did not finish in two minutes");
        }
        return (process.ExitCode, output.Result + errors.Result);
    }

    private IDbConnection Open()
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(DatabaseConnectionString);
        connection.Open();
        return connection;
    }

    private static void Exec(IDbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandTimeout = 180;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
