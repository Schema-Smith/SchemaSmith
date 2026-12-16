// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

/// <summary>
/// The refusal an account gets when it cannot install the helpers names a grant and a section of the SchemaQuench reference.
/// The section must exist under that name and state the same grant for each engine, or the message and the docs disagree.
/// </summary>
[TestFixture]
public class KindleRefusalDocsTests
{
    private static string Reference()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Join(dir.FullName, "SchemaSmith.sln"))) dir = dir.Parent;
        return File.ReadAllText(Path.Join(dir!.FullName, "docs", "end-user", "reference", "schemaquench.md")).Replace("`", "");
    }

    [Test]
    public void TheSectionTheRefusalPointsAt_Exists()
    {
        Assert.That(Reference(), Does.Contain($"### {KindleRefusedException.SectionName}"));
    }

    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void TheSection_StatesTheSameGrantAsTheRefusal(Platform platform)
    {
        Assert.That(Reference(), Does.Contain(KindleRefusedException.Grant(platform)), $"{platform}: the reference and the refusal name different grants");
    }
}
