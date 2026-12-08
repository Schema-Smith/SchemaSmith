// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.Shared;

/// <summary>
/// SQL Server and PostgreSQL: a table another session holds in an open transaction (SQL Server: it altered the table;
/// PostgreSQL: it took ACCESS EXCLUSIVE). Extraction commands have no time limit by default, so the extraction waited as
/// long as the other session held on. It now stops within Source:LockTimeoutSeconds, says why, and writes no file for the
/// table.
/// </summary>
[NonParallelizable]
public abstract class HeldTableLockExtractionSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }
    protected abstract string AdminDatabase { get; }
    protected abstract string CreateTables { get; }
    protected abstract string HoldTheTable { get; }
    protected abstract void DropDatabase(IDbConnection admin, string database);

    private IConfigurationRoot _config = null!;
    private string _db = "";

    private string Connection(string database) =>
        ConnectionString.Build(Platform, _config[$"{ConfigPrefix}:Server"], database, _config[$"{ConfigPrefix}:User"], _config[$"{ConfigPrefix}:Password"],
            _config[$"{ConfigPrefix}:Port"], ConnectionString.ReadProperties(_config, $"{ConfigPrefix}:ConnectionProperties"));

    private IDbConnection Open(string database)
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(Connection(database));
        connection.Open();
        return connection;
    }

    private static void Run(IDbConnection connection, string sql, IDbTransaction transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 120;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [SetUp]
    public void CreateTheDatabase()
    {
        FactoryContainer.Clear();
        _config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _db = $"probe_held_{Guid.NewGuid():N}"[..24];
        using (var admin = Open(AdminDatabase)) Run(admin, $"CREATE DATABASE {_db}");
        using (var source = Open(_db)) Run(source, CreateTables);
        // The helpers are installed first, so the run under the hold times only the wait.
        var quiet = new Dictionary<string, string>();
        Assert.That(Extract(quiet, lockTimeoutSeconds: null), Is.Null, "setup: the quiet extraction failed");
        Assert.That(quiet.Keys.Any(k => k.Contains("/Tables/", StringComparison.OrdinalIgnoreCase) && k.Contains("busy_t", StringComparison.OrdinalIgnoreCase)), Is.True,
            "setup: a quiet extraction writes no busy_t table file, so the check below would prove nothing; written: " + string.Join(", ", quiet.Keys));
    }

    [TearDown]
    public void DropTheDatabase()
    {
        using var admin = Open(AdminDatabase);
        DropDatabase(admin, _db);
    }

    [Test]
    public void ATableAnotherSessionHolds_StopsTheExtraction_WithinTheSetting_SayingWhy_AndTheTableIsNotWritten()
    {
        var written = new Dictionary<string, string>();
        RunFailedException stopped;
        var clock = new Stopwatch();
        using (var holder = Open(_db))
        {
            var transaction = holder.BeginTransaction();
            Run(holder, HoldTheTable, transaction);
            try
            {
                clock.Start();
                stopped = Extract(written, lockTimeoutSeconds: "10");
                clock.Stop();
            }
            finally
            {
                transaction.Rollback();
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(stopped, Is.Not.Null, "the extraction ran on past a table it could not read; written: " + string.Join(", ", written.Keys));
            Assert.That(stopped?.Message ?? "(no refusal)", Does.Contain("is held by another session (its DDL, or a lock it took)").And.Contain("Source:LockTimeoutSeconds"),
                "the refusal says why and names the setting");
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(19)), "the extraction waited well past Source:LockTimeoutSeconds (10)");
            Assert.That(written.Keys.Where(k => k.Contains("/Tables/", StringComparison.OrdinalIgnoreCase) && k.Contains("busy_t", StringComparison.OrdinalIgnoreCase)), Is.Empty,
                "the held table was written");
        });
    }

    private RunFailedException Extract(Dictionary<string, string> written, string lockTimeoutSeconds)
    {
        var file = Substitute.For<IFile>();
        file.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
            .Do(ci => written[ci.ArgAt<string>(0).Replace('\\', '/')] = ci.ArgAt<string>(1));
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", Substitute.For<ILog>());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            FactoryContainer.Register(file);
            FactoryContainer.Register(Substitute.For<IDirectory>());
            var values = new Dictionary<string, string>
            {
                ["Source:Platform"] = Platform.ToString(),
                ["Source:Server"] = _config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1",
                ["Source:Port"] = _config[$"{ConfigPrefix}:Port"],
                ["Source:User"] = _config[$"{ConfigPrefix}:User"],
                ["Source:Password"] = _config[$"{ConfigPrefix}:Password"],
                ["Source:Database"] = _db,
                ["Source:LockTimeoutSeconds"] = lockTimeoutSeconds,
                ["Product:Path"] = "."
            };
            foreach (var kv in ConnectionString.ReadProperties(_config, $"{ConfigPrefix}:ConnectionProperties"))
                values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            foreach (var kind in new[] { "Functions", "Views", "Procedures", "TableTriggers" })
                values[$"ShouldCast:{kind}"] = "false";
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
            try
            {
                new SchemaTongs(Platform).CastTemplate();
                return null;
            }
            catch (RunFailedException ex)
            {
                return ex;
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
    }
}
