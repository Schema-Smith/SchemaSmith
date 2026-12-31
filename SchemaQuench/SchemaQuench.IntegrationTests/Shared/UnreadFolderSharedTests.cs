// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A misnamed folder in a template is read by nothing. A run says so as a warning that --ExitNonZeroOnWarning counts, before
/// it takes what the folder declares for removed.
/// </summary>
public abstract class UnreadFolderSharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "UnreadFolderProduct";

    [Test]
    public void AMisnamedFolder_IsACountedWarning_AndTheRightNameIsNot()
    {
        WritePackage("", "View");
        WriteFile("View", "unread_folder_v.sql", "SELECT 1");
        var misnamed = RunDrift("--WhatIf --ExitNonZeroOnWarning");
        Directory.Move(Path.Join(TemplateDir, "View"), Path.Join(TemplateDir, "Views"));
        var named = RunDrift("--WhatIf --ExitNonZeroOnWarning");

        Assert.Multiple(() =>
        {
            Assert.That(misnamed.Log.Where(l => l?.StartsWith("WARN", StringComparison.Ordinal) == true),
                Has.Exactly(1).Matches<string>(l => l.Contains("Nothing reads the folder 'Templates/Main/View'") && l.Contains("Did you mean 'Views'?")), misnamed.Describe());
            Assert.That(misnamed.ExitCode, Is.EqualTo(1), misnamed.Describe());
            Assert.That(named.Log, Has.None.Contains("Nothing reads the folder"));
            Assert.That(named.ExitCode, Is.Zero, named.Describe());
        });
    }
}
