// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace DataTongs.IntegrationTests.Shared;

/// <summary>
/// A first run, as a new user makes it: the settings file the installers ship, with only the source and one table filled
/// in, and the tool started in the folder holding it. Its blank paths mean that folder.
/// </summary>
[NonParallelizable]
public abstract class ShippedSettingsRunSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }
    protected abstract string Database { get; }
    protected abstract string DatabaseConnectionString { get; }

    private const string Table = "dt_first_run";

    [Test]
    public void TheShippedFile_WithOnlyTheSourceAndATableFilledIn_WritesItsFilesWhereItRuns()
    {
        var workDir = Path.Join(Path.GetTempPath(), $"FirstRun_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(DatabaseConnectionString);
        connection.Open();
        try
        {
            Exec(connection, $"DROP TABLE IF EXISTS {Table}");
            Exec(connection, $"CREATE TABLE {Table} (id INT NOT NULL PRIMARY KEY, note VARCHAR(20) NULL)");
            Exec(connection, $"INSERT INTO {Table} (id, note) VALUES (1, 'first run')");
            WriteSettings(workDir);

            var (exitCode, output) = Run(workDir);

            var files = Directory.GetFiles(workDir).Select(Path.GetFileName).ToList();
            var content = files.SingleOrDefault(f => f!.EndsWith($"{Table}.tabledata", StringComparison.Ordinal));
            Assert.That(content, Is.Not.Null, $"exit {exitCode}; files: {string.Join(", ", files)}; output:\n{output}");
            var writesScripts = WritesScripts(connection);
            Assert.Multiple(() =>
            {
                // This folder is in no template, so nothing can declare a content token and the script holds its rows. Below
                // MySQL 8.0 no script is written at all: exit 1, an incomplete run.
                Assert.That(exitCode, Is.EqualTo(writesScripts ? 0 : 1), output);
                Assert.That(output, writesScripts
                    ? Does.Contain("ContentPath '.' is not within a template").And.Not.Contains("Incomplete:")
                    : Does.Contain("automatic data delivery requires MySQL 8.0").And.Contains("Incomplete: 1 delivery script(s) not written"));
                Assert.That(File.ReadAllText(Path.Join(workDir, content)), Does.Contain("first run"));
                var script = files.SingleOrDefault(f => f!.StartsWith("Populate ", StringComparison.Ordinal));
                Assert.That(script != null, Is.EqualTo(writesScripts), string.Join(", ", files));
                if (script != null) Assert.That(File.ReadAllText(Path.Join(workDir, script)), Does.Contain("first run").And.Not.Contain("{{"));
            });
        }
        finally
        {
            Exec(connection, $"DROP TABLE IF EXISTS {Table}");
            Directory.Delete(workDir, true);
        }
    }

    private void WriteSettings(string workDir)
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
        foreach (var property in ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"))
            source["ConnectionProperties"]![property.Key] = property.Value;
        settings["Tables"] = new JArray(new JObject { ["Name"] = Table });
        File.WriteAllText(Path.Join(workDir, "DataTongs.settings.json"), settings.ToString());
    }

    private static (int ExitCode, string Output) Run(string workDir)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workDir
        };
        // The test run's own settings reach it through these; a user's first run has none.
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

    private bool WritesScripts(IDbConnection connection)
    {
        using var probe = connection.CreateCommand();
        return Platform != Platform.MySQL || TargetVersionDetector.Detect(probe, Platform, Database).ServerComparable >= 800;
    }

    private static void Exec(IDbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
