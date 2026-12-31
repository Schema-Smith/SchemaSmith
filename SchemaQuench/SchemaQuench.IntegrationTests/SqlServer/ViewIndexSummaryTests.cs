// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;
using Schema.Configuration;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture(false)]
[TestFixture(true)]
public class ViewIndexSummaryTests(bool legacyEncoding) : ViewIndexSummarySharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => OnTheLegacyEncodingDatabase ? FixtureSetup.LegacyEncodingDb : FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";

    protected override IReadOnlyDictionary<string, string> EngineSettings =>
        legacyEncoding ? new Dictionary<string, string> { [SettingsKeys.CompatEncoding] = "legacy" } : new Dictionary<string, string>();

    protected override void WriteView(string definitionTail = "", string clusteredKey = "id")
    {
        WritePackage("", "Indexed Views");
        WriteFile("Tables", $"dbo.{Prefix}_t.json", $$"""
            { "Schema": "dbo", "Name": "{{Prefix}}_t", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": false } ] }
            """);
        WriteFile("Indexed Views", $"dbo.{Prefix}_v.json", $$"""
            { "Schema": "dbo", "Name": "{{Prefix}}_v", "Definition": "SELECT id, a FROM dbo.{{Prefix}}_t{{definitionTail}}",
              "Indexes": [ { "Name": "{{Prefix}}_cx", "Unique": true, "Clustered": true, "IndexColumns": "{{clusteredKey}}" },
                           { "Name": "{{Prefix}}_declared", "IndexColumns": "a" } ] }
            """);
    }

    protected override void DropObjects()
    {
        if (legacyEncoding && !OnTheLegacyEncodingDatabase) UseTheLegacyEncodingDatabase();
        Exec($"IF OBJECT_ID('dbo.{Prefix}_v') IS NOT NULL DROP VIEW dbo.{Prefix}_v; IF OBJECT_ID('dbo.{Prefix}_t') IS NOT NULL DROP TABLE dbo.{Prefix}_t;");
    }

    protected override void MakeTheIndexByHand() => Exec($"CREATE INDEX {HandMade} ON dbo.{Prefix}_v (a, id)");
    protected override bool TheIndexIsThere() => Count($"SELECT COUNT(*) FROM sys.indexes WHERE name = '{HandMade}'") == 1;

    // SQL Server drops every other index of a view before its clustered one, and only the declared ones come back.
    [Test]
    public void AChangedClusteredIndexTakesTheIndexWithIt_AndTheSummaryCountsIt([Values] bool preventDrop)
    {
        DeployThenMakeTheIndexByHand();
        WriteView(clusteredKey: "id,a");
        AssertTheIndexGoes(preventDrop);
    }
}
