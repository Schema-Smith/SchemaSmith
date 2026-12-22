// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace Schema.UnitTests;

[TestFixture]
public class IntegrationFixturesTests
{
    private static Fixture Only(string text) =>
        IntegrationFixtures.Resolve(IntegrationFixtures.Classes("T/T.IntegrationTests/SqlServer/A.cs", text)).Single();

    private const string Body = "\npublic class A\n{\n    [Test]\n    public void T() { }\n}\n";

    [TestCase("[Explicit(\"start it; then run [this] by hand\")]\n[Category(\"SqlServer\")]")]
    [TestCase("[Category(\"SqlServer\")]\n// why; and how\n[Explicit]")]
    [TestCase("[TestFixture, Category(\"SqlServer\"), Explicit(\"by hand\")]")]
    [TestCase("[Explicit(\"one; \"\n    + \"two\")]\n[TestCase(new[] { 1 })]\n[Category(\"SqlServer\")]")]
    public void AnAttributeIsReadWhateverSurroundsIt(string attributes)
    {
        var fixture = Only("namespace N;\n\n" + attributes + Body);

        Assert.That(fixture.Explicit, Is.True);
        Assert.That(fixture.Categories, Is.EqualTo(new[] { "SqlServer" }));
        Assert.That(fixture.Class.FullName, Is.EqualTo("N.A"));
    }

    [TestCase("// [Explicit] with [Category(\"SqlServer\")], once\n[TestFixture]")]
    [TestCase("/// <summary>[Explicit], [Category(\"SqlServer\")]</summary>")]
    [TestCase("[Description(\"not Explicit\")]")]
    public void AnAttributeNamedInACommentOrAStringIsNotOne(string attributes)
    {
        var fixture = Only("namespace N;\n" + attributes + Body);

        Assert.That(fixture.Explicit, Is.False);
        Assert.That(fixture.Categories, Is.Empty);
    }

    [Test]
    public void AFixtureTakesItsTestsCategoriesAndExplicitFromItsBase()
    {
        var fixture = Only("namespace N;\n[Category(\"MySQL\")]\n[Explicit]\npublic abstract class B\n{\n    [TestCase(1)]\n"
                           + "    public void T(int i) { }\n}\n\npublic class A : B\n{\n}\n");

        Assert.That(fixture.Class.Name, Is.EqualTo("A"));
        Assert.That(fixture.Categories, Is.EqualTo(new[] { "MySQL" }));
        Assert.That(fixture.Explicit, Is.True);
    }

    [TestCase("N", ExpectedResult = true)]
    [TestCase("N.Inner", ExpectedResult = true)]
    [TestCase("Nearby", ExpectedResult = false)]
    public bool ASetUpFixturesCategoryReachesItsNamespaceAndBelow(string ns)
    {
        var setUp = IntegrationFixtures.Classes("T/T.IntegrationTests/SqlServer/S.cs",
            "namespace N;\n[Category(\"SqlServer\")]\n[SetUpFixture]\npublic class S\n{\n}\n");
        var fixture = IntegrationFixtures.Classes("T/T.IntegrationTests/SqlServer/A.cs", $"namespace {ns};" + Body);

        return IntegrationFixtures.Resolve([.. setUp, .. fixture]).Single().Categories.Contains("SqlServer");
    }

    [Test]
    public void AHelperClassBesideAFixtureIsNotAFixture() =>
        Assert.That(Only("namespace N;\npublic class Helper\n{\n}\n[TestFixture]" + Body).Class.Name, Is.EqualTo("A"));
}
