// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
public class NewDefinitionCheckTests : NewDefinitionCheckSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "NewDefinitionCheckProduct";

    private static string Package(string specification, string body) =>
        "SET @ss_saved_sql_mode = @@SESSION.sql_mode;\nSET SESSION sql_mode = 'ORACLE';\nDROP PACKAGE IF EXISTS `ndc_k`;\nDELIMITER //\n"
        + $"CREATE PACKAGE `ndc_k` AS {specification} END //\nCREATE PACKAGE BODY `ndc_k` AS {body} END ndc_k //\nDELIMITER ;\nSET SESSION sql_mode = @ss_saved_sql_mode;\n";

    private const string F = "FUNCTION f RETURN INT", G = "FUNCTION g RETURN INT";

    private bool HasPackages => Count("SELECT SchemaSmith_ServerVersionNum()") >= 1003;

    [TearDown]
    public void DropPackages()
    {
        if (!HasPackages) return;
        Exec("SET SESSION sql_mode = 'ORACLE'");
        Exec("DROP PACKAGE IF EXISTS `ndc_k`");
        Exec($"DROP PACKAGE IF EXISTS `{Trial}`");
        Exec("SET SESSION sql_mode = DEFAULT");
    }

    [TestCase(F + ";", F + " AS BEGIN RETUR 1; END;", TestName = "ARefusedPackage_StaysWithItsGrants_BodySyntax")]
    [TestCase(F + "; " + G + ";", F + " AS BEGIN RETURN 1; END;", TestName = "ARefusedPackage_StaysWithItsGrants_BodyLacksAFunction")]
    [TestCase("FUNCTIO f;", F + " AS BEGIN RETURN 1; END;", TestName = "ARefusedPackage_StaysWithItsGrants_SpecificationSyntax")]
    public void ARefusedPackage_StaysWithItsGrants(string specification, string body)
    {
        if (!HasPackages) Assert.Ignore("Packages arrived in MariaDB 10.3.");
        WriteFile("Objects", "ndc_k.sql", Package(F + ";", F + " AS BEGIN RETURN 1; END;"));
        Deploy();
        Exec("SET SESSION sql_mode = 'ORACLE'");
        Exec($"GRANT EXECUTE ON PACKAGE `{MainDb}`.`ndc_k` TO '{Account}'@'%'");
        Exec($"GRANT EXECUTE ON PACKAGE BODY `{MainDb}`.`ndc_k` TO '{Account}'@'%'");
        Exec("SET SESSION sql_mode = DEFAULT");
        var (specificationBefore, bodyBefore) = (Live("PACKAGE", "ndc_k"), Live("PACKAGE BODY", "ndc_k"));
        WriteFile("Objects", "ndc_k.sql", Package(specification, body));

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(bodyBefore, Is.Not.Null, "set-up");
            Assert.That(Live("PACKAGE", "ndc_k"), Is.EqualTo(specificationBefore));
            Assert.That(Live("PACKAGE BODY", "ndc_k"), Is.EqualTo(bodyBefore));
            Assert.That(Granted("ndc_k"), Is.EqualTo(2));
            Assert.That(string.Join("\n", run.Log), Does.Contain("The server refused the new definition of package `ndc_k`"));
            Assert.That(TrialsLeft(), Is.Zero);
        });
    }

    [Test]
    public void APackageWhoseFunctionIsRenamed_IsReplaced()
    {
        if (!HasPackages) Assert.Ignore("Packages arrived in MariaDB 10.3.");
        WriteFile("Objects", "ndc_k.sql", Package(F + ";", F + " AS BEGIN RETURN 1; END;"));
        Deploy();
        WriteFile("Objects", "ndc_k.sql", Package(G + ";", G + " AS BEGIN RETURN ndc_k.g(); END;"));

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Live("PACKAGE BODY", "ndc_k"), Does.Contain("FUNCTION g"));
            Assert.That(TrialsLeft(), Is.Zero);
        });
    }

    [Test]
    public void AnAccountThatCannotLock_KeepsATriggerThatNamesAColumnTheTableLacks()
    {
        var run = DeployAnUnknownColumnWithoutTheLockRight(out var before);

        Assert.Multiple(() =>
        {
            Assert.That(Live("TRIGGER", "ndc_g"), Is.EqualTo(before));
            Assert.That(string.Join("\n", run.Log), Does.Contain("The server refused the new definition of trigger `ndc_g`"));
        });
    }
}
