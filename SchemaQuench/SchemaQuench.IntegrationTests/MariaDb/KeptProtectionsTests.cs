// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
public class KeptProtectionsTests : KeptProtectionsMySqlFamilySharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";

    // Encryption needs a server with a key: run this class on one (file_key_management) to cover it.
    [Test]
    public void EncryptionThePackageLeavesOut_Stays_AndFalseTakesItOff()
    {
        if (Count("SELECT COUNT(*) FROM information_schema.PLUGINS WHERE PLUGIN_TYPE = 'ENCRYPTION' AND PLUGIN_STATUS = 'ACTIVE'") == 0)
            Assert.Ignore("This server has no encryption key.");
        void Write(string settings)
        {
            WritePackage("");
            WriteFile("Tables", $"{Table}.json", $$"""
                { "Name": "{{Table}}", {{settings}} "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false } ],
                  "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
                """);
        }
        // MariaDB 10.2 writes `ENCRYPTED`=YES, later releases `ENCRYPTED`='YES'.
        string Options() => Convert.ToString(Scalar($"SELECT REPLACE(REPLACE(UPPER(CREATE_OPTIONS), '`', ''), CHAR(39), '') FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}'"));
        const string kept = "Kept encryption on kp_t: the package does not set it. \"Encrypted\": true declares it, \"Encrypted\": false switches it off";
        Write(""" "Encrypted": true, """);
        Deploy();
        Assert.That(Options(), Does.Contain("ENCRYPTED=YES"));

        Write("");
        var preview = Deploy(whatIf: true);
        var deploy = Deploy();
        var afterKept = Options();
        Write(""" "Encrypted": false, """);
        var off = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(afterKept, Does.Contain("ENCRYPTED=YES"));
            foreach (var run in new[] { preview, deploy })
            {
                Assert.That(Warnings(run), Has.Exactly(1).EndsWith(kept), string.Join("\n", run.Log));
                Assert.That(run.Audit, Is.Empty, run.DescribeAudit());
            }
            Assert.That(Options(), Does.Not.Contain("ENCRYPTED=YES"));
            Assert.That(Warnings(off), Has.Exactly(1).EndsWith("Switching encryption off on kp_t, as the package declares: its data is written unencrypted"), string.Join("\n", off.Log));
        });
    }
}
