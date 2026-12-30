// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NSubstitute;
using Microsoft.Extensions.Configuration;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

[TestFixture]
public class ConfigHelperTests
{
    private IEnvironment _mockEnvironment;

    [SetUp]
    public void SetUp()
    {
        _mockEnvironment = Substitute.For<IEnvironment>();
        _mockEnvironment.CommandLine.Returns("app.exe");
        FactoryContainer.Register<IEnvironment>(_mockEnvironment);
    }

    [TearDown]
    public void TearDown()
    {
        FactoryContainer.Clear();
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_ReturnsConfigurationRoot()
    {
        var logLines = new List<string>();
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", s => logLines.Add(s));

        Assert.That(config, Is.Not.Null);
        Assert.That(config, Is.InstanceOf<IConfigurationRoot>());
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_RegistersConfigInFactoryContainer()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });

        var resolved = FactoryContainer.Resolve<IConfigurationRoot>();
        Assert.That(resolved, Is.Not.Null);
        Assert.That(resolved, Is.SameAs(config));
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_ReturnsCachedConfig_WhenCalledTwice()
    {
        var config1 = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });
        var config2 = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });

        Assert.That(config2, Is.SameAs(config1));
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_ReturnsPreviouslyRegisteredConfig()
    {
        var mockConfig = Substitute.For<IConfigurationRoot>();
        FactoryContainer.Register(mockConfig);

        var result = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });

        Assert.That(result, Is.SameAs(mockConfig));
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_LogsAppName()
    {
        var logLines = new List<string>();
        ConfigHelper.GetAppSettingsAndUserSecrets("MyTool", s => logLines.Add(s));

        Assert.That(logLines, Has.Some.Matches<string>(s => s == "MyTool"));
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_AppLogLine_DoesNotContainHardcodedPlatform()
    {
        // Platform is read from Product.json at runtime, not hardcoded in the startup banner.
        // The log line containing the app name must not carry a hardcoded engine string.
        var logLines = new List<string>();
        ConfigHelper.GetAppSettingsAndUserSecrets("MyTool", s => logLines.Add(s));

        var appLine = logLines.FirstOrDefault(s => s.Contains("MyTool"));
        Assert.That(appLine, Is.Not.Null);
        Assert.That(appLine, Does.Not.Contain("SqlServer"));
        Assert.That(appLine, Does.Not.Contain("PostgreSQL"));
        Assert.That(appLine, Does.Not.Contain("MySQL"));
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_UsesSmithySettingsPrefix()
    {
        // Set an environment variable with SmithySettings_ prefix and verify it's picked up
        _mockEnvironment.CommandLine.Returns("app.exe");
        Environment.SetEnvironmentVariable("SmithySettings_TestKey", "TestValue");
        try
        {
            var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });
            var value = config["TestKey"];
            Assert.That(value, Is.EqualTo("TestValue"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SmithySettings_TestKey", null);
        }
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_DoesNotUseQuenchSettingsPrefix()
    {
        // Set an environment variable with QuenchSettings_ prefix and verify it's NOT picked up
        // This is the key behavioral change - QuenchSettings_ prefix has been removed
        _mockEnvironment.CommandLine.Returns("app.exe");
        Environment.SetEnvironmentVariable("QuenchSettings_TestKey2", "ShouldNotAppear");
        try
        {
            var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });
            var value = config["TestKey2"];
            Assert.That(value, Is.Null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("QuenchSettings_TestKey2", null);
        }
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_UsesConfigFileSwitch()
    {
        // Create a temp config file with a known value
        var tempFile = System.IO.Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(tempFile, """{"CustomKey": "CustomValue"}""");
            _mockEnvironment.CommandLine.Returns($"app.exe --ConfigFile:{tempFile}");

            var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });
            Assert.That(config["CustomKey"], Is.EqualTo("CustomValue"));
        }
        finally
        {
            System.IO.File.Delete(tempFile);
        }
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_CommandLineOverrideWinsOverConfigFile()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """{"MinimumVersion": "10", "Untouched": "keepme"}""");
            _mockEnvironment.CommandLine.Returns($"app.exe --ConfigFile:{tempFile} --MinimumVersion=99");

            var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });

            Assert.That(config["MinimumVersion"], Is.EqualTo("99"));
            Assert.That(config["Untouched"], Is.EqualTo("keepme"));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    // The documented order: the command line over the environment over the settings file, each layer present or not.
    [TestCase(true, true, "cli")]
    [TestCase(true, false, "cli")]
    [TestCase(false, true, "env")]
    [TestCase(false, false, "file")]
    public void ASettingInSeveralLayers_TakesTheHighestLayersValue(bool onCommandLine, bool inEnvironment, string expected)
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """{"PrecedenceProbe": "file"}""");
            _mockEnvironment.CommandLine.Returns($"app.exe --ConfigFile:{tempFile}" + (onCommandLine ? " --PrecedenceProbe=cli" : ""));
            Environment.SetEnvironmentVariable("SmithySettings_PrecedenceProbe", inEnvironment ? "env" : null);

            var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });

            Assert.That(config["PrecedenceProbe"], Is.EqualTo(expected));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SmithySettings_PrecedenceProbe", null);
            File.Delete(tempFile);
        }
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_CommandLineNestedOverride_UsesColonPath()
    {
        _mockEnvironment.CommandLine.Returns("app.exe --Source__Server=cli-host");

        var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });

        Assert.That(config["Source:Server"], Is.EqualTo("cli-host"));
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_HandlesNullLogLine()
    {
        // Should not throw when logLine is null
        Assert.DoesNotThrow(() => ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", null));
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_UsesToolSpecificSettingsFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "TestApp.settings.json");
        try
        {
            File.WriteAllText(settingsFile, """{"ToolSpecificKey": "FoundIt"}""");
            var originalDir = Directory.GetCurrentDirectory();
            Directory.SetCurrentDirectory(tempDir);
            try
            {
                var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });
                Assert.That(config["ToolSpecificKey"], Is.EqualTo("FoundIt"));
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    // The settings library leaves out a file above the folder it is given, and one it takes for hidden, as if there were none.
    [TestCase("../case", "s.json", false)]
    [TestCase("a/../../case", "s.json", false)]
    [TestCase("../a folder", "my settings.json", false)]
    [TestCase("../case", "s.json", true)]
    [TestCase("../a folder", "my settings.json", true)]
    [TestCase("../case", ".s.json", true)]
    [TestCase(".", ".s.json", false)]
    public void GetAppSettingsAndUserSecrets_ReadsTheFileThatExists_WhereverItIs(string folder, string name, bool fullPath)
    {
        InAWorkFolder(work =>
        {
            Directory.CreateDirectory(Path.Join(work, "a"));
            var file = Path.GetFullPath(Path.Join(work, folder, name));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, """{"CustomKey": "CustomValue"}""");
            _mockEnvironment.CommandLine.Returns($"app.exe \"--ConfigFile:{(fullPath ? file : $"{folder}/{name}")}\"");

            var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });

            Assert.That(config["CustomKey"], Is.EqualTo("CustomValue"));
            Assert.That(ConfigHelper.ReadNoSettingsFile(config), Is.False);
        });
    }

    [Test]
    [Platform("Win")]
    public void GetAppSettingsAndUserSecrets_ReadsAFileMarkedHidden()
    {
        InAWorkFolder(work =>
        {
            var file = Path.Join(work, "s.json");
            File.WriteAllText(file, """{"CustomKey": "CustomValue"}""");
            File.SetAttributes(file, FileAttributes.Hidden | FileAttributes.System);
            _mockEnvironment.CommandLine.Returns("app.exe --ConfigFile:s.json");

            Assert.That(ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { })["CustomKey"], Is.EqualTo("CustomValue"));
        });
    }

    [Test]
    public void GetAppSettingsAndUserSecrets_AFileThatCannotBeLoaded_StopsTheRun()
    {
        InAWorkFolder(work =>
        {
            File.WriteAllText(Path.Join(work, "..", "s.json"), "{ not Json");
            _mockEnvironment.CommandLine.Returns("app.exe --ConfigFile:../s.json");

            Assert.That(() => ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { }), Throws.TypeOf<InvalidDataException>().With.Message.Contains("s.json"));
        });
    }

    [Test]
    public void ReadNoSettingsFile_IsTrue_OnlyForAToolsOwnConfigurationWithoutAFile()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets($"NoSuchTool{Guid.NewGuid():N}", _ => { });

        Assert.That(ConfigHelper.ReadNoSettingsFile(config), Is.True);
        Assert.That(ConfigHelper.ReadNoSettingsFile(new ConfigurationBuilder().Build()), Is.False, "one that a host registered");
    }

    private static void InAWorkFolder(Action<string> run)
    {
        var root = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var work = Path.Join(root, "work");
        Directory.CreateDirectory(work);
        var before = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(work);
        try
        {
            run(work);
        }
        finally
        {
            Directory.SetCurrentDirectory(before);
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void ConfigHelper_DoesNotHavePlatformConstant()
    {
        // Verify via reflection that ConfigHelper no longer has a Platform constant
        var field = typeof(ConfigHelper).GetField("Platform",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        Assert.That(field, Is.Null, "ConfigHelper should not have a Platform constant - platform is read from Product");
    }

    [Test]
    public void ResolveLogPath_RelativePath_ResolvesAgainstProcessCwd()
    {
        _mockEnvironment.CommandLine.Returns("app.exe --LogPath:rellogs");

        var resolved = ConfigHelper.ResolveLogPath();

        Assert.That(Path.IsPathRooted(resolved), Is.True, "relative --LogPath must resolve to an absolute path");
        Assert.That(resolved, Is.EqualTo(Path.GetFullPath("rellogs").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
    }

    // A switch left without a value falls back to the default, so the argument check that runs next can report it.
    [TestCase("app.exe --LogPath ./logs")]
    [TestCase("app.exe --LogPath=")]
    [TestCase("app.exe --LogPath:")]
    public void ResolveLogPath_ValuelessSwitch_FallsBackToToolDir(string commandLine)
    {
        _mockEnvironment.CommandLine.Returns(commandLine);

        var expected = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Assert.That(ConfigHelper.ResolveLogPath(), Is.EqualTo(expected));
    }

    [Test]
    public void ResolveLogPath_Unspecified_FallsBackToToolDir()
    {
        _mockEnvironment.CommandLine.Returns("app.exe");

        var expected = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Assert.That(ConfigHelper.ResolveLogPath(), Is.EqualTo(expected));
    }

    // A --ConfigFile that does not exist used to run with no settings, or with a same-named file from the tool's own
    // folder, and say nothing.
    [Test]
    public void CheckStartupSettings_ExplicitConfigFileThatDoesNotExist_StopsTheRun_NamingThePath()
    {
        var name = $"missing-{Guid.NewGuid():N}.json";
        _mockEnvironment.CommandLine.Returns($"app.exe --ConfigFile:{name}");
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("TestApp", _ => { });

        var ex = Assert.Throws<RunFailedException>(() => ConfigHelper.CheckStartupSettings(config, _ => { }));

        Assert.That(ex!.Message, Does.Contain(Path.GetFullPath(name)));
    }

    [Test]
    public void CheckStartupSettings_DefaultSettingsFileAbsent_IsNotAnError()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets($"NoSuchTool{Guid.NewGuid():N}", _ => { });

        Assert.DoesNotThrow(() => ConfigHelper.CheckStartupSettings(config, _ => { }));
    }

    [TestCase("LogHygiene:ScrubTokens", "DeployKey", "ScrubTokens")]
    [TestCase("LogHygiene:ScrubToken:0", "DeployKey", "ScrubToken")]
    [TestCase("LogHygiene:LogTokens", "no", "LogTokens")]
    [TestCase("LogHygiene:ApiKey", "true", "ApiKey")]
    public void CheckStartupSettings_LogHygieneTheToolsCannotRead_WarnsNamingTheKey(string key, string value, string named)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([new KeyValuePair<string, string>(key, value)]).Build();
        var warnings = new List<string>();

        ConfigHelper.CheckStartupSettings(config, warnings.Add);

        Assert.That(warnings, Has.Count.EqualTo(1).And.Some.Contains($"LogHygiene:{named} "));
    }

    [Test]
    public void CheckStartupSettings_ValidLogHygiene_DoesNotWarn()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["LogHygiene:LogTokens"] = "False",
            ["LogHygiene:ScrubTokens:0"] = "DeployKey",
            ["LogHygiene:ScrubPatterns:0"] = "*Salt*",
            ["LogHygiene:AllowTokens:0"] = "PublicToken"
        }).Build();
        var warnings = new List<string>();

        ConfigHelper.CheckStartupSettings(config, warnings.Add);

        Assert.That(warnings, Is.Empty);
    }

    [TestCase(null, ".")]
    [TestCase("", ".")]
    [TestCase("   ", ".")]
    [TestCase(" out ", "out")]
    [TestCase("out", "out")]
    public void PathSetting_TrimsTheValue_AndTreatsBlankAsTheCurrentDirectory(string value, string expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([new KeyValuePair<string, string>("Product:Path", value)]).Build();

        Assert.That(ConfigHelper.PathSetting(config, "Product:Path"), Is.EqualTo(expected));
    }

    // SchemaTongs printed "./Extracted\Templates\Main\Tables\dbo.Album.json" on Windows: the setting kept its forward
    // slash and every path built from it added the platform's own.
    [Test]
    public void PathSetting_UsesThePlatformsSeparatorThroughout()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([new KeyValuePair<string, string>("Product:Path", "./Extracted/Main")]).Build();

        Assert.That(ConfigHelper.PathSetting(config, "Product:Path"),
            Is.EqualTo(string.Join(Path.DirectorySeparatorChar, ".", "Extracted", "Main")));
    }
}
