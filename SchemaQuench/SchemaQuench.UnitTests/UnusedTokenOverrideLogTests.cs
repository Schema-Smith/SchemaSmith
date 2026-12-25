// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.UnitTests;

// A misspelled override was listed with the settings at the top of the log and never used, so the run reached the
// database the package names while its log showed the other one.
[TestFixture]
public class UnusedTokenOverrideLogTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void AnOverrideThatMatchesNoToken_IsNamedAsNotUsed(bool validate)
    {
        var log = Run(validate, ("ScriptTokens:MainDbb", "app_staging"), ("ScriptTokens:Regsitry", ""), ("ScriptTokens:MAINDB", "app_test"));

        Assert.That(NotUsed(log), Is.EqualTo(new[]
        {
            "Script token override 'MainDbb' matches no token in Product.json and is not used.",
            "Script token override 'Regsitry' matches no token in Product.json and is not used."
        }));
        log.DidNotReceiveWithAnyArgs().Warn(default(object));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OverridesThatAllMatch_LogNothingMore(bool validate)
    {
        Assert.That(NotUsed(Run(validate, ("ScriptTokens:maindb", "app_test"))), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NoOverrides_LogNothingMore(bool validate)
    {
        Assert.That(NotUsed(Run(validate)), Is.Empty);
        Assert.That(NotUsed(Run(validate, ("ScriptTokens", ""))), Is.Empty, "a settings file with an empty ScriptTokens section");
    }

    private static List<string> NotUsed(ILog log) =>
        log.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(ILog.Info)).Select(c => c.GetArguments()[0]?.ToString() ?? "")
            .Where(m => m.Contains("override")).ToList();

    private static ILog Run(bool validate, params (string Key, string Value)[] overrides)
    {
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            var log = Substitute.For<ILog>();
            try
            {
                const string packagePath = "Product";
                var productPath = Path.Join(packagePath, "Product.json");
                var file = Substitute.For<IFile>();
                var directory = Substitute.For<IDirectory>();
                var environment = Substitute.For<IEnvironment>();
                directory.Exists(packagePath).Returns(true);
                file.Exists(productPath).Returns(true);
                file.ReadAllText(productPath).Returns(
                    """{ "Name": "TokenProduct", "Platform": "SqlServer", "ScriptFolders": [], "ScriptTokens": { "MainDb": "app_dev" } }""");
                environment.CommandLine.Returns(validate ? "SchemaQuench.exe --Validate" : "SchemaQuench.exe");
                var settings = new Dictionary<string, string> { ["SchemaPackagePath"] = packagePath, ["Target:Server"] = "primary-server" };
                foreach (var (key, value) in overrides) settings[key] = value;
                FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
                FactoryContainer.Register(file);
                FactoryContainer.Register(directory);
                FactoryContainer.Register(environment);
                LogFactory.Register("ProgressLog", log);
                LogFactory.Register("ErrorLog", Substitute.For<ILog>());

                if (validate) Program.Main(["--Validate"]);
                else _ = new ProductQuench();
                return log;
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
    }
}
