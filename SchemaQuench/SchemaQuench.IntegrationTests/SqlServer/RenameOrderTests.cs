// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class RenameOrderTests : RenameOrderSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "RenameOrderProduct";

    [Test]
    public void ARenamedColumn_DoesNotGetItsDefaultAgain()
    {
        DropTheTables();
        string Defaulted(string name, string old = null) => Column(name, old).Replace("\"Nullable\"", "\"Default\": \"(1 + 2)\", \"Nullable\"");
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Defaulted("a")])));
        Deploy();

        Package(("ro_a", Table("ro_a", columns: [Defaulted("b", "a")])));
        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Plan(deploy, false), Has.Length.EqualTo(1).And.All.Contains(" renamed from "), string.Join(" | ", deploy.Log));
            Assert.That(Plan(preview, true), Is.EqualTo(Plan(deploy, false)), "the preview lists what the deploy does");
        });
        DropTheTables();
    }

    // A mask the package leaves out is kept, and follows its column through both renames.
    [Test]
    public void AMaskLeftOutOfThePackage_FollowsItsColumnThroughAChain([Values] bool legacyEncoding)
    {
        if (legacyEncoding) UseTheLegacyEncodingDatabase();
        DropTheTables();
        string Masked(string name) => Column(name).Replace("\"Nullable\"", "\"DataMaskFunction\": \"default()\", \"Nullable\"");
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Column("a"), Masked("b")])), ("ro_b", Table("ro_b", columns: [Masked("a"), Column("b")])));
        Deploy();
        Exec("INSERT dbo.ro_a (id, a, b) VALUES (10, 1, 2)");
        Exec("INSERT dbo.ro_b (id, a, b) VALUES (20, 3, 4)");

        Package(("ro_b", Table("ro_b", "ro_a", [Column("b", "a"), Column("c", "b")])), ("ro_c", Table("ro_c", "ro_b", [Column("b", "a"), Column("c", "b")])));
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(TableRows("ro_a", "ro_b", "ro_c"), Is.EqualTo("ro_a=none ro_b=10 ro_c=20"));
            Assert.That(Scalar("SELECT STUFF((SELECT ',' + OBJECT_NAME([object_id]) + '.' + [name] FROM sys.masked_columns WHERE OBJECT_NAME([object_id]) LIKE 'ro[_]%' AND is_masked = 1 ORDER BY 1 FOR XML PATH('')), 1, 1, '')"),
                Is.EqualTo("ro_b.c,ro_c.b"));
        });
        DropTheTables();
    }
}
