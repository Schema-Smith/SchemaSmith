// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

// What a package leaves out about a mask, versioning, retention or the primary key stays as the server has it, with a warning; what it
// says, the deploy does. The settings are read differently on the JSON and on the XML transport, so their tests run on both.
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class KeptProtectionsTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "KeptProtectionsProduct";

    private const string Key = """{ "Name": "[PK_kp]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" }""";
    private const string Versioned = """ "IsTemporal": true, "HistoryTableSchema": "[dbo]", "HistoryTableName": "[kp_past]", """;
    private const string DropTables = """
        IF OBJECTPROPERTY(OBJECT_ID('dbo.kp'), 'TableTemporalType') = 2 ALTER TABLE dbo.kp SET (SYSTEM_VERSIONING = OFF);
        IF OBJECTPROPERTY(OBJECT_ID('dbo.kp_new'), 'TableTemporalType') = 2 ALTER TABLE dbo.kp_new SET (SYSTEM_VERSIONING = OFF);
        IF OBJECT_ID('dbo.kp') IS NOT NULL DROP TABLE dbo.kp; IF OBJECT_ID('dbo.kp_new') IS NOT NULL DROP TABLE dbo.kp_new; IF OBJECT_ID('dbo.kp_past') IS NOT NULL DROP TABLE dbo.kp_past; IF OBJECT_ID('dbo.kp_Hist') IS NOT NULL DROP TABLE dbo.kp_Hist;
        """;

    [SetUp]
    public void DropLeftovers()
    {
        if (Count("SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))") < 13) Assert.Ignore("Data masks and system versioning are SQL Server 2016.");
        Exec(DropTables);
    }

    [TearDown]
    public void DropThem() => Exec(DropTables);

    private static string Table(string settings, string mask, string indexes, string emailType = "NVARCHAR(100)", string name = "kp", string columnName = "email", string more = "") => $$"""
        { "Schema": "[dbo]", "Name": "[{{name}}]", {{settings}}
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                       { "Name": "[{{columnName}}]", "DataType": "{{emailType}}", "Nullable": true{{mask}}{{more}} } ],
          "Indexes": [ {{indexes}} ] }
        """;

    private void Write(string json, bool legacy)
    {
        if (legacy && !OnTheLegacyEncodingDatabase)
        {
            UseTheLegacyEncodingDatabase();
            Exec(DropTables);
        }
        WritePackage("");
        WriteFile("Tables", "dbo.kp.json", json);
    }

    private object Mask(string table = "kp", string column = "email") =>
        Scalar($"SELECT masking_function FROM sys.masked_columns WHERE [object_id] = OBJECT_ID('dbo.{table}') AND [name] = '{column}' AND is_masked = 1");

    private static string[] Warnings(DeployResult result) => result.Log.Where(l => l.StartsWith("WARN ", StringComparison.Ordinal)).ToArray();

    [Test]
    public void AMaskThePackageLeavesOut_Stays_AndIsNamed([Values] bool legacy)
    {
        Write(Table("", """, "DataMaskFunction": "email()" """, Key), legacy);
        Deploy();

        Write(Table("", "", Key), legacy);
        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Mask(), Is.EqualTo("email()"));
            Assert.That(Warnings(deploy), Has.Exactly(1).EndsWith("Kept the data mask email() on [dbo].[kp].[email]: the package does not set it. \"DataMaskFunction\": \"email()\" declares it, \"DataMaskFunction\": \"\" takes it off"), string.Join("\n", deploy.Log));
            Assert.That(Warnings(preview), Has.Exactly(1).EndsWith("Kept the data mask email() on [dbo].[kp].[email]: the package does not set it. \"DataMaskFunction\": \"email()\" declares it, \"DataMaskFunction\": \"\" takes it off"), string.Join("\n", preview.Log));
            Assert.That(preview.Audit, Is.Empty, preview.DescribeAudit());
            Assert.That(deploy.Audit, Is.Empty, deploy.DescribeAudit());
        });
    }

    // The column is altered to its new type with the mask in the statement: an ALTER COLUMN without it takes the mask off.
    [Test]
    public void AMaskThePackageLeavesOut_StaysThroughAChangeOfTheColumnAndItsRenames()
    {
        Write(Table("", """, "DataMaskFunction": "email()" """, Key), legacy: false);
        Deploy();

        Write(Table(""" "OldName": "[kp]", """, "", Key, "NVARCHAR(200)", "kp_new", "mail", """, "OldName": "[email]" """), legacy: false);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Mask("kp_new", "mail"), Is.EqualTo("email()"));
            Assert.That(Count("SELECT max_length FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.kp_new') AND [name] = 'mail'"), Is.EqualTo(400), "the type did change");
        });
    }

    [Test]
    public void AMaskThePackageEmpties_IsTakenOff_AndNamed([Values] bool legacy)
    {
        Write(Table("", """, "DataMaskFunction": "email()" """, Key), legacy);
        Deploy();

        Write(Table("", """, "DataMaskFunction": "" """, Key), legacy);
        var deploy = Deploy();
        var again = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Mask(), Is.Null);
            Assert.That(Warnings(deploy), Has.Exactly(1).Contains("Taking the data mask off [dbo].[kp].[email]"), string.Join("\n", deploy.Log));
            Assert.That(Warnings(again), Is.Empty);
        });
    }

    [Test]
    public void VersioningThePackageLeavesOut_Stays_WithItsHistoryTable([Values] bool legacy)
    {
        Write(Table(Versioned, "", Key), legacy);
        Deploy();
        Exec("INSERT dbo.kp (id, email) VALUES (1, 'a'); UPDATE dbo.kp SET email = 'b'");

        Write(Table("", "", Key), legacy);
        var preview = Deploy(whatIf: true);
        var deploy = Deploy();
        Exec("UPDATE dbo.kp SET email = 'c'");

        Assert.Multiple(() =>
        {
            Assert.That(Scalar("SELECT OBJECT_NAME(history_table_id) FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.kp')"), Is.EqualTo("kp_past"));
            Assert.That(Count("SELECT COUNT(*) FROM dbo.kp_past"), Is.EqualTo(2), "both old values are kept");
            Assert.That(Warnings(deploy), Has.Exactly(1).EndsWith("Kept system versioning on [dbo].[kp]: the package does not set it. \"IsTemporal\": true declares it, \"IsTemporal\": false switches it off"), string.Join("\n", deploy.Log));
            Assert.That(Warnings(preview), Has.Exactly(1).EndsWith("Kept system versioning on [dbo].[kp]: the package does not set it. \"IsTemporal\": true declares it, \"IsTemporal\": false switches it off"), string.Join("\n", preview.Log));
            Assert.That(preview.Audit, Is.Empty, preview.DescribeAudit());
            Assert.That(deploy.Audit, Is.Empty, deploy.DescribeAudit());
        });
    }

    // The file still lists the period columns as ordinary ones: that says nothing about versioning either.
    [Test]
    public void VersioningThePackageLeavesOut_Stays_WhenTheFileListsThePeriodColumns([Values] bool legacy, [Values("warn", "fail")] string policy)
    {
        const string periodColumns = """ }, { "Name": "[ValidFrom]", "DataType": "DATETIME2(7)", "Nullable": false }, { "Name": "[ValidTo]", "DataType": "DATETIME2(7)", "Nullable": false """;
        var settings = new Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = policy };
        Write(Table(""" "IsTemporal": true, """, "", Key), legacy);
        Deploy(settings: settings);
        Exec("INSERT dbo.kp (id, email) VALUES (1, 'a'); UPDATE dbo.kp SET email = 'b'");

        Write(Table("", "", Key, more: periodColumns), legacy);
        var deploy = Deploy(settings: settings);
        Exec("UPDATE dbo.kp SET email = 'c'");

        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT COUNT(*) FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.kp') AND temporal_type = 2"), Is.EqualTo(1), "still versioned");
            Assert.That(Count("SELECT COUNT(*) FROM dbo.kp_Hist"), Is.EqualTo(2), "both old values are kept");
            Assert.That(Warnings(deploy), Has.Exactly(1).Contains("Kept system versioning on [dbo].[kp]"), string.Join("\n", deploy.Log));
            Assert.That(deploy.Audit.Where(a => a.ObjectType is "column" or "table"), Is.Empty, deploy.DescribeAudit());
        });
    }

    [Test]
    public void VersioningThePackageSwitchesOff_GoesOff_AndIsNamed([Values] bool legacy)
    {
        Write(Table(Versioned, "", Key), legacy);
        Deploy();

        Write(Table(""" "IsTemporal": false, """, "", Key), legacy);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT OBJECTPROPERTY(OBJECT_ID('dbo.kp'), 'TableTemporalType')"), Is.Zero);
            Assert.That(Warnings(deploy), Has.Exactly(1).Contains("Switching system versioning off on [dbo].[kp]"), string.Join("\n", deploy.Log));
        });
    }

    [Test]
    public void ARetentionThePackageLeavesOut_IsNotManaged([Values] bool legacy)
    {
        if (Count("SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))") < 14) Assert.Ignore("History retention is SQL Server 2017.");
        Write(Table(Versioned + """ "HistoryRetentionPeriod": "6 MONTHS", """, "", Key), legacy);
        Deploy();

        Write(Table(Versioned, "", Key), legacy);
        Deploy();
        Assert.That(Scalar("SELECT history_retention_period_unit_desc FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.kp')"), Is.EqualTo("MONTH"));

        Write(Table(Versioned + """ "HistoryRetentionPeriod": "INFINITE", """, "", Key), legacy);
        Deploy();
        Assert.That(Scalar("SELECT history_retention_period_unit_desc FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.kp')"), Is.EqualTo("INFINITE"));
    }

    [Test]
    public void APrimaryKeyThePackageLeavesOut_Stays_AndIsNamed([Values] bool legacy, [Values] bool dropUnknown)
    {
        Write(Table("", "", Key), legacy);
        Deploy();
        if (dropUnknown) Exec("EXEC sp_dropextendedproperty N'ProductName', N'SCHEMA', N'dbo', N'TABLE', N'kp', N'INDEX', N'PK_kp'");

        Write(Table("", "", """{ "Name": "[IX_kp]", "IndexColumns": "[email]" }"""), legacy);
        var preview = Deploy(whatIf: true, dropUnknownIndexes: dropUnknown);
        var deploy = Deploy(dropUnknownIndexes: dropUnknown);

        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.kp') AND is_primary_key = 1"), Is.EqualTo(1));
            Assert.That(Count("SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.kp') AND [name] = 'IX_kp'"), Is.EqualTo(1), "the declared index is created");
            Assert.That(Warnings(deploy), Has.Exactly(1).Contains("Kept primary key [dbo].[kp].[PK_kp]"), string.Join("\n", deploy.Log));
            Assert.That(Warnings(preview), Has.Exactly(1).Contains("Kept primary key [dbo].[kp].[PK_kp]"), string.Join("\n", preview.Log));
            Assert.That(preview.Audit.Concat(deploy.Audit).Where(a => a.ObjectName.Contains("PK_kp")), Is.Empty);
        });
    }

    [Test]
    public void AnotherDeclaredPrimaryKey_StillReplacesTheOldOne()
    {
        Write(Table("", "", Key), legacy: false);
        Deploy();

        Write(Table("", "", """{ "Name": "[PK_other]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id] DESC" }"""), legacy: false);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Scalar("SELECT [name] FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.kp') AND is_primary_key = 1"), Is.EqualTo("PK_other"));
            Assert.That(Warnings(deploy).Where(w => w.Contains("Kept")), Is.Empty);
        });
    }

    [Test]
    public void ADeclaredClusteredIndexOverAKeyLeftOut_IsRefusedByName()
    {
        Write(Table("", "", Key), legacy: false);
        Deploy();

        Write(Table("", "", """{ "Name": "[CX_kp]", "Clustered": true, "IndexColumns": "[email]" }"""), legacy: false);
        var deploy = Deploy(expectSuccess: false);

        Assert.That(deploy.Failure, Is.Not.Null, "one clustered index would have to go");
        Assert.Multiple(() =>
        {
            Assert.That(deploy.Failure!.Error, Does.Contain("[CX_kp]").And.Contain("[PK_kp]"), deploy.Failure.Error);
            Assert.That(Count("SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.kp') AND is_primary_key = 1"), Is.EqualTo(1));
        });
    }

    [Test]
    public void ARebuildOfATableWhosePrimaryKeyIsLeftOut_IsRefused()
    {
        Write(Table("", "", Key), legacy: false);
        Deploy();

        Write(Table(""" "RebuildPolicy": { "Mode": "ALWAYS" }, """, "", "", "NVARCHAR(200)"), legacy: false);
        var deploy = Deploy(expectSuccess: false);

        Assert.That(deploy.Failure, Is.Not.Null, "the copy would have no primary key");
        Assert.Multiple(() =>
        {
            Assert.That(deploy.Failure!.Error, Does.Contain("Table rebuild refused").And.Contain("[PK_kp]"), deploy.Failure.Error);
            Assert.That(Count("SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.kp') AND is_primary_key = 1"), Is.EqualTo(1));
        });
    }
}
