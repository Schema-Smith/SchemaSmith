// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Configuration;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A VECTOR column, which the catalog lists as an alias of varbinary: an unchanged package leaves the column and an index
/// on it alone, and a real change is named by the type it changes from. SQL Server 2025 only.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class VectorColumnRedeployTests : ObjectScriptDeployFixture
{
    private const string Table = "vcr_t", Index = "vix_vcr_t_e";
    private bool _is2025;

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => OnTheLegacyEncodingDatabase ? FixtureSetup.LegacyEncodingDb : FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "VectorColumnRedeployProduct";

    private string Qualified => $"[{MainDb}].[dbo].[{Table}]";

    [OneTimeSetUp]
    public void ReadTheVersion() => _is2025 = Count("SELECT CONVERT(INT, PARSENAME(CONVERT(VARCHAR(64), SERVERPROPERTY('ProductVersion')), 4))") >= 17;

    [SetUp]
    public void Require2025()
    {
        if (!_is2025) Assert.Ignore("The vector type is SQL Server 2025 (major 17) and later.");
        DropIt();
        PreviewFeatures("ON");
    }

    [TearDown]
    public void PutBack()
    {
        if (!_is2025) return;
        DropIt();
        PreviewFeatures("OFF");
    }

    private void DropIt() => Exec($"DROP TABLE IF EXISTS {Qualified}");

    // float16 and vector indexes are behind this switch.
    private void PreviewFeatures(string state) => Exec($"EXEC [{MainDb}].sys.sp_executesql N'ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = {state}'");

    private void WriteTable(string type)
    {
        WritePackage("");
        WriteFile("Tables", Table + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Table}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[e]", "DataType": "{{type}}", "Nullable": true } ],
              "Indexes": [ { "Name": "[pk_{{Table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);
    }

    private string LastChanged() => Scalar($"SELECT CONVERT(VARCHAR(30), modify_date, 126) FROM [{MainDb}].sys.tables WHERE [object_id] = OBJECT_ID(N'{Qualified}')")?.ToString();

    private static string[] ColumnLines(DeployResult run) =>
        run.Log.Where(l => l != null && (l.Contains("Altering Column", StringComparison.Ordinal) || l.Contains("Destructive change", StringComparison.Ordinal))).ToArray();

    [TestCase("VECTOR(3)", false)]
    [TestCase("vector(3)", false)]
    [TestCase("VECTOR(3, float32)", false)]
    [TestCase("VECTOR( 3 , FLOAT16 )", false)]
    [TestCase("VECTOR(3)", true)]
    [TestCase("VECTOR(3, float32)", true)]
    public void AnUnchangedVectorColumn_IsLeftAlone(string type, bool legacyEncoding)
    {
        if (legacyEncoding) { UseTheLegacyEncodingDatabase(); Require2025(); }
        WriteTable(type);
        Deploy();
        Exec($"INSERT INTO {Qualified} (id, e) VALUES (1, '[1,2,3]')");
        var before = LastChanged();

        var again = Deploy(settings: new Dictionary<string, string> { [SettingsKeys.DestructiveChangePolicy] = "fail" }, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(ColumnLines(again), Is.Empty, "nothing in the package changed");
            Assert.That(again.Failure, Is.Null, "the deploy goes through under the fail policy");
            Assert.That(LastChanged(), Is.EqualTo(before), "the table was not altered");
        });
    }

    [Test]
    public void AVectorIndexThePackageDoesNotDeclare_StaysOnAnUnchangedColumn()
    {
        WriteTable("VECTOR(3)");
        Deploy();
        Exec($"INSERT INTO {Qualified} (id, e) SELECT value, CAST('[' + CAST(value AS VARCHAR(9)) + ',1,2]' AS VECTOR(3)) FROM GENERATE_SERIES(1, 1200)");
        Exec($"EXEC [{MainDb}].sys.sp_executesql N'CREATE VECTOR INDEX [{Index}] ON [dbo].[{Table}]([e]) WITH (METRIC = ''cosine'')'");

        Deploy();
        Deploy();

        Assert.That(Count($"SELECT COUNT(*) FROM [{MainDb}].sys.indexes WHERE [object_id] = OBJECT_ID(N'{Qualified}') AND [name] = N'{Index}'"), Is.EqualTo(1),
            "the vector index was made by hand and unknown indexes are kept");
    }

    [TestCase("VECTOR(3)", "VECTOR(4)", "VECTOR(3) -> VECTOR(4)")]
    [TestCase("VECTOR(3, float16)", "VARBINARY(100)", "VECTOR(3, FLOAT16) -> VARBINARY(100)")]
    public void AChangedVectorColumn_IsRefusedByItsOwnTypeName(string from, string to, string named)
    {
        WriteTable(from);
        Deploy();
        Exec($"INSERT INTO {Qualified} (id, e) VALUES (1, '[1,2,3]')");
        WriteTable(to);

        var changed = Deploy(settings: new Dictionary<string, string> { [SettingsKeys.DestructiveChangePolicy] = "fail" }, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(string.Join("\n", changed.Log), Does.Contain(named), "the refusal names the type the column has");
            Assert.That(Count($"SELECT COUNT(*) FROM {Qualified} WHERE CAST(e AS VARCHAR(100)) LIKE '%3.0%'"), Is.EqualTo(1), "the value is still there");
        });
    }
}
