// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using NSubstitute;
using Schema.Domain;
using Schema.Isolators;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Validation.Checks;

[TestFixture]
public class AlwaysMarkerCheckTests
{
    private const string PackagePath = @"C:\pkg";

    private IDirectory _mockDirectory;

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        _mockDirectory = Substitute.For<IDirectory>();
        FactoryContainer.Register(_mockDirectory);
        _mockDirectory.Exists(PackagePath).Returns(true);
    }

    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    private List<Finding> Check(params string[] fileNames)
    {
        var paths = fileNames.Select(n => Path.Join(PackagePath, "Templates", "Main", "Before Scripts", n)).ToArray();
        _mockDirectory.GetFiles(PackagePath, "*.sql", SearchOption.AllDirectories).Returns(paths);
        return new AlwaysMarkerCheck().Run(new ValidationContext(new Product { Name = "Acme", Platform = Platform.SqlServer }, new List<Template>(), PackagePath)).ToList();
    }

    // The marker counts only as the last thing in the name, in uppercase; anywhere else the script quietly runs once.
    [TestCase("[ALWAYS] 01 Grants.sql")]
    [TestCase("01 Grants [ALWAYS] v2.sql")]
    [TestCase("01 Grants [always].sql")]
    [TestCase("01 Grants [Always].sql")]
    public void AMarkerThatDoesNotCount_IsAWarningSayingTheScriptRunsOnce(string fileName)
    {
        var findings = Check(fileName);

        Assert.That(findings, Has.Exactly(1).Items, fileName);
        Assert.Multiple(() =>
        {
            Assert.That(findings[0].Code, Is.EqualTo("SS-ALW-001"));
            Assert.That(findings[0].Severity, Is.EqualTo(Severity.Warning));
            Assert.That(findings[0].Location, Does.EndWith(fileName));
            Assert.That(findings[0].Message, Does.Contain("runs once").And.Contain("end of the name"));
        });
    }

    [Test]
    public void AMarkerAtTheEnd_AndAScriptWithoutOne_AreClean()
    {
        Assert.That(Check("01 Grants [ALWAYS].sql", "02 Seed.sql", "03 Notes about always.sql"), Is.Empty);
    }

    [Test]
    public void TheCheckIsRegistered()
    {
        Assert.That(ValidationCheckRegistry.Default().OfType<AlwaysMarkerCheck>(), Has.Exactly(1).Items);
    }
}
