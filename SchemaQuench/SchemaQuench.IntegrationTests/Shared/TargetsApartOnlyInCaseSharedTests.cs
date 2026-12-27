// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.Checkpointing;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>One run over two targets whose names differ only in case, on a server that keeps them apart.</summary>
[NonParallelizable]
public abstract class TargetsApartOnlyInCaseSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string AdminDatabase { get; }
    protected abstract string ProductName { get; }

    private string _package = "";

    [SetUp]
    public void NameThePackage() => _package = Path.Join(Path.GetTempPath(), $"ApartInCase_{Guid.NewGuid():N}");

    [TearDown]
    public void RemoveThePackage()
    {
        if (Directory.Exists(_package)) Directory.Delete(_package, true);
    }

    protected void WritePackage(string templateJson, params (string Path, string Content)[] files)
    {
        Write("Product.json", $$"""
            { "Name": "{{ProductName}}", "Platform": "{{Platform}}", "ValidationScript": "SELECT 1", "TemplateOrder": ["Main"], "ScriptFolders": [] }
            """);
        Write("Templates/Main/Template.json", templateJson);
        foreach (var (path, content) in files) Write($"Templates/Main/{path}", content);
    }

    protected void Write(string path, string content)
    {
        var file = Path.Join(_package, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    protected void Deploy()
    {
        var (exit, log) = Run("");
        var said = string.Join("\n", log.Where(l => l.StartsWith("Error ", StringComparison.Ordinal)));
        Assert.That(exit, Is.Not.EqualTo(2).And.Not.EqualTo(3), said);
        Assert.That(said, Is.Empty);
    }

    /// <summary>The exit code, and each log line after its level ("Warn ...").</summary>
    protected (int? Exit, string[] Log) Run(string switches, params (string Key, string Value)[] settings)
    {
        lock (FactoryContainer.SharedLockObject)
        {
            var errors = Substitute.For<ILog>();
            var progress = Substitute.For<ILog>();
            var environment = Substitute.For<IEnvironment>();
            environment.CommandLine.Returns($"SchemaQuench.exe {switches}");
            FactoryContainer.Register(environment);
            LogFactory.Register("ErrorLog", errors);
            LogFactory.Register("ProgressLog", progress);
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            TemplateTargetsTestSupport.ClearTargetFilters(config);
            TemplateTargetsTestSupport.ClearTemplateTargets(config);
            config["SchemaPackagePath"] = _package;
            var before = settings.Select(s => (s.Key, Value: config[s.Key])).ToList();
            foreach (var (key, value) in settings) config[key] = value;
            try
            {
                Program.Main([]);
                var log = errors.ReceivedCalls().Concat(progress.ReceivedCalls())
                    .Select(c => $"{c.GetMethodInfo().Name} {c.GetArguments().FirstOrDefault()}").ToArray();
                return (environment.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "Exit").Select(c => (int?)c.GetArguments()[0]).FirstOrDefault(), log);
            }
            finally
            {
                config["SchemaPackagePath"] = string.Empty;
                foreach (var (key, value) in before) config[key] = value;
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    protected object Scalar(string database, string sql)
    {
        using var connection = Open(database);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    protected void Exec(string database, string sql)
    {
        using var connection = Open(database);
        using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    protected IDbConnection Open(string database)
    {
        var config = FactoryContainer.Resolve<IConfigurationRoot>();
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(ConnectionString.Build(Platform, config["Target:Server"], database,
            config["Target:User"], config["Target:Password"], config["Target:Port"], ConnectionString.ReadProperties(config, "Target:ConnectionProperties")));
        connection.Open();
        return connection;
    }
}
