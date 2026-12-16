// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace DataTongs.IntegrationTests.Shared;

/// <summary>
/// A data extraction whose first connection fails ends as a run the user can fix: one line naming the database, the engine's
/// words and the setting to check, which the tool exits 2 on, never an unhandled exception with its stack.
/// </summary>
[NonParallelizable]
public abstract class FirstConnectionFailureSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }
    protected abstract string ExistingDatabase { get; }

    [Test]
    public void AnUnknownDatabase_EndsTheRun_NamingTheDatabaseSetting()
    {
        var error = Extract("ss_no_such_db_ft", password: null);

        Assert.That(error.Message, Does.StartWith("Unable to connect to the source database ss_no_such_db_ft: "));
        Assert.That(error.Message, Does.EndWith("Check Source:Database, and that Source:User may connect to it."));
        Assert.That(error.InnerException, Is.InstanceOf<System.Data.Common.DbException>(), "the engine's error is kept for the error log");
    }

    [Test]
    public void AWrongPassword_EndsTheRun_NamingTheCredentialSettings()
    {
        var error = Extract(ExistingDatabase, password: "Wrong-Password-1x!");

        Assert.That(error.Message, Does.StartWith($"Unable to connect to the source database {ExistingDatabase}: "));
        Assert.That(error.Message, Does.EndWith("Check Source:User and Source:Password."));
    }

    private RunFailedException Extract(string database, string password)
    {
        var productPath = Path.Join(Path.GetTempPath(), $"FirstConnection_{Guid.NewGuid():N}");
        lock (FactoryContainer.SharedLockObject)
        {
            var saved = FactoryContainer.Resolve<IConfigurationRoot>();
            try
            {
                var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
                var values = new Dictionary<string, string>
                {
                    ["Source:Server"] = config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1",
                    ["Source:Port"] = config[$"{ConfigPrefix}:Port"],
                    ["Source:User"] = config[$"{ConfigPrefix}:User"],
                    ["Source:Password"] = password ?? config[$"{ConfigPrefix}:Password"],
                    ["Source:Database"] = database,
                    ["ScriptPath"] = Path.Join(productPath, "scripts"),
                    ["ContentPath"] = Path.Join(productPath, "content"),
                    ["Tables:0:Name"] = "t1",
                    ["Tables:0:KeyColumns"] = "id",
                };
                foreach (var kv in ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"))
                    values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
                LogFactory.Clear();
                FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values!).Build());
                FactoryContainer.Register(Substitute.For<IEnvironment>());
                LogFactory.Register("ErrorLog", Substitute.For<ILog>());
                LogFactory.Register("ProgressLog", Substitute.For<ILog>());
                var tongs = new global::DataTongs.DataTongs(Platform);
                return Assert.Throws<RunFailedException>(() => tongs.CastData())!;
            }
            finally
            {
                FactoryContainer.Register<IConfigurationRoot>(saved);
                if (Directory.Exists(productPath)) Directory.Delete(productPath, true);
            }
        }
    }
}
