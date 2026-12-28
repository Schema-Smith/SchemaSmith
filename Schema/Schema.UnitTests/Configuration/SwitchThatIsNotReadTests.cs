// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Schema.Configuration;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.UnitTests.Configuration;

/// <summary>
/// <c>--Target:DestructiveChangePolicy:fail</c> set the whole Target section to "DestructiveChangePolicy:fail": the policy kept its
/// default, the deploy ran, and only the log's echo showed it. A password written so was printed as typed.
/// </summary>
[TestFixture]
[NonParallelizable]
public class SwitchThatIsNotReadTests
{
    private IEnvironment _environment;

    [SetUp]
    public void SetUp()
    {
        _environment = Substitute.For<IEnvironment>();
        FactoryContainer.Register(_environment);
    }

    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    private void Typed(string switches) => _environment.CommandLine.Returns($"app.exe {switches}");

    [TestCase(SettingsTool.SchemaQuench, "--Target:DestructiveChangePolicy:fail", "--Target:DestructiveChangePolicy=<value>")]
    [TestCase(SettingsTool.SchemaQuench, "--Target:Password:S3cr:et", "--Target:Password=<value>")]
    [TestCase(SettingsTool.SchemaQuench, "--Target:Password:S3cret==", "--Target:Password=<value>")]
    [TestCase(SettingsTool.SchemaQuench, "--Target:ConnectionProperties:SslPassword:S3cr=et", "--Target:ConnectionProperties:SslPassword=<value>")]
    [TestCase(SettingsTool.SchemaQuench, "--ScriptTokens:Region:S3cret=", "--ScriptTokens:Region=<value>")]
    [TestCase(SettingsTool.SchemaQuench, "--Target:ConnectionProperties:Encrypt:true", "--Target:ConnectionProperties:Encrypt=<value>")]
    [TestCase(SettingsTool.SchemaQuench, "--ScriptTokens:Region:EU", "--ScriptTokens:Region=<value>")]
    [TestCase(SettingsTool.SchemaQuench, "--Target:Nope:1", "--Target:Nope=<value>")]
    [TestCase(SettingsTool.SchemaQuench, "--Target=x", "--Target:<setting>=<value>")]
    [TestCase(SettingsTool.SchemaTongs, "--ShouldCast:Tables:false", "--ShouldCast:Tables=<value>")]
    [TestCase(SettingsTool.SchemaTongs, "--Source:Password:S3cret", "--Source:Password=<value>")]
    [TestCase(SettingsTool.DataTongs, "--ShouldCast:MergeUpdate:false", "--ShouldCast:MergeUpdate=<value>")]
    [TestCase(SettingsTool.SchemaShears, "--LogHygiene:LogTokens:false", "--LogHygiene:LogTokens=<value>")]
    public void AValueForAWholeSection_StopsTheRun_WithTheFormThatWorks_AndNotTheValue(SettingsTool tool, string typed, string form)
    {
        Typed(typed);
        Assert.That(() => SettingsContract.RefuseSectionSwitches(tool), Throws.TypeOf<RunFailedException>()
            .With.Message.EndsWith($": {form}").And.Message.Contains("Nothing was run").And.Message.Not.Contains("S3cr"));
    }

    [TestCase(SettingsTool.SchemaQuench, "--Target:DestructiveChangePolicy=fail --Target__Server:db --WhatIf --Tables:dbo.a,dbo.b --SchemaPackagePath:C:\\pkg --Target:ConnectionProperties:Encrypt=true --ScriptTokens:Region=a:b --Target:Databases:0=x --Target:TemplateTargets:Secrets:Databases:0=x --LogHygiene:ScrubTokens:0=a --DeploymentHistory:true --LogPath:C:\\logs --verbose:true --report:./r")]
    [TestCase(SettingsTool.SchemaTongs, "--Source__Server:db --ShouldCast:Tables=false --WriteSchemasOnly --FolderMapping:Tables=T --ConnectionString:Server=db;Password=x")]
    [TestCase(SettingsTool.DataTongs, "--TemplatePath:C:\\t --DeliveryEncoding:Xml --ConfigureDataDelivery --ContentPath:c --Tables:0:Name=dbo.a --Tables:0:SelectColumns=id,n --Tables:0:KeyColumns=id --Tables:0:Filter:x --Tables:0:MergeType=Insert --Tables:12:VariantName=v")]
    [TestCase(SettingsTool.SchemaShears, "--Source:C:\\full --Manifest:m --AlwaysInclude:a --Output:o --Zip:true --AllowDrops:true --OutputPath=o")]
    public void ASwitchTheToolReads_IsNeitherRefusedNorWarnedAbout(SettingsTool tool, string typed)
    {
        Typed(typed);
        Assert.DoesNotThrow(() => SettingsContract.RefuseSectionSwitches(tool));
        Assert.That(Warnings(tool), Is.Empty);
    }

    [TestCase(SettingsTool.SchemaQuench, "--Nope=1", "Nope")]
    [TestCase(SettingsTool.SchemaQuench, "--Nope:1", "Nope")]
    [TestCase(SettingsTool.SchemaQuench, "--Password:S3cret==", "Password")]
    [TestCase(SettingsTool.SchemaQuench, "--Traget:Server=db", "Traget:Server")]
    [TestCase(SettingsTool.SchemaTongs, "--Tables=x", "Tables")]
    [TestCase(SettingsTool.DataTongs, "--Output=x", "Output")]
    [TestCase(SettingsTool.DataTongs, "--Tables:Name=dbo.a", "Tables:Name")]
    [TestCase(SettingsTool.DataTongs, "--Tables:0:Fliter=x", "Tables:0:Fliter")]
    [TestCase(SettingsTool.DataTongs, "--Tables:0=dbo.a", "Tables:0")]
    [TestCase(SettingsTool.SchemaShears, "--SchemaPackagePath=x", "SchemaPackagePath")]
    public void ASwitchNothingReads_IsWarnedAboutLikeAMistypedSetting(SettingsTool tool, string typed, string key)
    {
        Typed(typed);
        Assert.That(Warnings(tool), Is.EqualTo(new[] { $"Configuration key '{key}' is not read by {tool} and will have no effect. Check for a typo." }));
    }

    // The '=' at the end of a base64 password made the password a part of the key, and the settings file's was used.
    [Test]
    public void APasswordThatHoldsAnEqualsSign_IsTheWholeValue_InTheFormThatIsRead()
    {
        Typed("--Target__Password:c2Vj== --Source:Password=a:b=c");
        Assert.That(CommandLineParser.ConfigOverrides, Is.EquivalentTo(new Dictionary<string, string> { ["Target:Password"] = "c2Vj==", ["Source:Password"] = "a:b=c" }));
    }

    // Named once: the settings check already warns about a member of a section the tool owns.
    [Test]
    public void AMistypedMemberOfAnOwnedSection_IsLeftToTheSettingsCheck()
    {
        Typed("--Target:Nope=1");
        Assert.That(Warnings(SettingsTool.SchemaQuench), Is.Empty);
    }

    [TestCase("--Target:Password:S3cret", "Target: Password:***")]
    [TestCase("--Target:Password:S3cret==", "Target: Password:***")]
    [TestCase("--Target:Password:S3cret=x", "Target: Password:***")]
    [TestCase("--Password:S3cret==", "Password: ***")]
    [TestCase("--Target:ConnectionProperties:Password:S3cret", "Target: ConnectionProperties:Password:***")]
    [TestCase("--Nope:ApiKey=S3cret", "Nope: ApiKey=***")]
    [TestCase("--Target:Port:5432", "Target: Port:5432")]
    public void TheLogNeverShowsASecretTypedAfterAColon(string typed, string line)
    {
        Typed(typed);
        var config = new ConfigurationBuilder().AddInMemoryCollection(CommandLineParser.ConfigOverrides).Build();
        List<string> command = [], settings = [];
        ConfigurationLogger.LogCommandLine(config, command.Add);
        ConfigurationLogger.LogConfiguration(config, settings.Add);
        Assert.Multiple(() =>
        {
            Assert.That(command.Select(l => l.Trim()), Does.Contain(line));
            Assert.That(string.Join("\n", command.Concat(settings)), Does.Not.Contain("S3cret"));
        });
    }

    [Test]
    public void EveryMemberOfATableDataTongsReads_IsKnown()
    {
        var root = TestContext.CurrentContext.TestDirectory;
        while (root != null && !File.Exists(Path.Join(root, "SchemaSmith.sln"))) root = Path.GetDirectoryName(root);
        var members = Regex.Matches(File.ReadAllText(Path.Join(root, "DataTongs", "DataTongs.cs")), @" = t\[""(\w+)""\]").Select(m => m.Groups[1].Value).ToList();
        Typed(string.Join(" ", members.Select(m => $"--Tables:0:{m}=x")));

        Assert.That(members, Has.Count.GreaterThanOrEqualTo(6));
        Assert.That(Warnings(SettingsTool.DataTongs), Is.Empty);
    }

    // Every switch a tool's code asks for by name is one the warning knows, or a working switch would be called unread.
    [Test]
    public void EverySwitchTheToolsAskFor_IsKnown()
    {
        var root = TestContext.CurrentContext.TestDirectory;
        while (root != null && !File.Exists(Path.Join(root, "SchemaSmith.sln"))) root = Path.GetDirectoryName(root);
        var unknown = new List<string>();
        var seen = 0;
        foreach (var tool in Enum.GetValues<SettingsTool>())
            foreach (var file in Directory.GetFiles(Path.Join(root, tool.ToString()), "*.cs", SearchOption.TopDirectoryOnly))
                foreach (Match match in Regex.Matches(File.ReadAllText(file), @"ValueOfSwitch\(""(\w+)"""))
                {
                    seen++;
                    if (!SettingsContract.ReadsSwitch(tool, match.Groups[1].Value)) unknown.Add($"{tool}: {match.Groups[1].Value}");
                }
        Assert.Multiple(() =>
        {
            Assert.That(seen, Is.GreaterThan(10));
            Assert.That(unknown, Is.Empty);
        });
    }

    private static List<string> Warnings(SettingsTool tool)
    {
        List<string> warnings = [];
        SettingsContract.WarnOnUnreadSwitches(tool, ["WhatIf", "verbose", "WriteSchemasOnly", "ConfigureDataDelivery", "Zip"], warnings.Add);
        return warnings;
    }
}
