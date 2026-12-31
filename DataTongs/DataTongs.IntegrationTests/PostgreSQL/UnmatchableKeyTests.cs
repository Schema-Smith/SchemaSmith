// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests.PostgreSQL;
using Schema.Isolators;
using Schema.Utility;

namespace DataTongs.IntegrationTests.PostgreSQL;

/// <summary>A table whose key a delivery cannot use is not extracted, and the files an earlier run wrote for it stay.</summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class UnmatchableKeyTests
{
    [TestCase("money", "1")]
    [TestCase("box", "((0,0),(1,1))")]
    public void ATableWhoseKeyIsOfThisType_IsRefusedByName_AndItsFilesStay(string type, string value)
    {
        var folder = Path.Join(Path.GetTempPath(), $"Unmatchable_{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        using var connection = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(ConnectionString.Build(Platform.PostgreSQL, config["PostgreSQL:Server"], FixtureSetup.MainDb,
            config["PostgreSQL:User"], config["PostgreSQL:Password"], config["PostgreSQL:Port"], ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties")));
        connection.Open();
        try
        {
            Exec(connection, $"DROP TABLE IF EXISTS public.dt_unmatchable; CREATE TABLE public.dt_unmatchable (k {type} NOT NULL, v int); INSERT INTO public.dt_unmatchable VALUES ('{value}', 1)");
            foreach (var file in new[] { "public.dt_unmatchable.tabledata", "Populate public.dt_unmatchable.sql" }) File.WriteAllText(Path.Join(folder, file), "as it was");

            var (exitCode, said) = Extract(config, folder);

            Assert.Multiple(() =>
            {
                Assert.That(exitCode, Is.EqualTo(2));
                Assert.That(said, Has.Some.Contains($"its rows cannot be found by column 'k': a column of type {type} cannot be a match column"));
                Assert.That(Directory.GetFiles(folder).Select(File.ReadAllText), Is.EqualTo(new[] { "as it was", "as it was" }), "the files of an earlier run, and no other");
            });
        }
        finally
        {
            Exec(connection, "DROP TABLE IF EXISTS public.dt_unmatchable");
            Directory.Delete(folder, true);
        }
    }

    private static (int ExitCode, List<string> Said) Extract(IConfiguration server, string folder)
    {
        var said = new List<string>();
        var log = Substitute.For<ILog>();
        log.When(l => l.Error(Arg.Any<object>())).Do(call => said.Add(call.Arg<object>()?.ToString()));
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Source:Server"] = server["PostgreSQL:Server"], ["Source:Port"] = server["PostgreSQL:Port"], ["Source:User"] = server["PostgreSQL:User"], ["Source:Password"] = server["PostgreSQL:Password"],
                ["Source:Database"] = FixtureSetup.MainDb, ["ShouldCast:OutputContentFiles"] = "true", ["ShouldCast:OutputScripts"] = "true", ["ContentPath"] = folder, ["ScriptPath"] = folder,
                ["Tables:0:Name"] = "public.dt_unmatchable", ["Tables:0:KeyColumns"] = "k"
            }).Build());
            LogFactory.Register("ProgressLog", log);
            LogFactory.Register("ErrorLog", log);
            try
            {
                var tool = new global::DataTongs.DataTongs(Platform.PostgreSQL);
                tool.CastData();
                return (tool.ExitCode, said);
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
    }

    private static void Exec(IDbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
