// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    protected override void WriteView(string definitionTail = "", string clusteredKey = "id", string columns = "id, a, c", bool withSecond = true)
    {
        WritePackage("", "Indexed Views");
        WriteFile("Tables", $"dbo.{Prefix}_t.json", $$"""
            { "Schema": "dbo", "Name": "{{Prefix}}_t", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": false }, { "Name": "c", "DataType": "INT", "Nullable": false } ] }
            """);
        WriteFile("Indexed Views", $"dbo.{Prefix}_v.json", $$"""
            { "Schema": "dbo", "Name": "{{Prefix}}_v", "Definition": "SELECT {{columns}} FROM dbo.{{Prefix}}_t{{definitionTail}}",
              "Indexes": [ { "Name": "{{Prefix}}_cx", "Unique": true, "Clustered": true, "IndexColumns": "{{clusteredKey}}" },
                           { "Name": "{{Prefix}}_declared", "IndexColumns": "a" }{{(withSecond ? $", {{ \"Name\": \"{Second}\", \"IndexColumns\": \"id\" }}" : "")}} ] }
            """);
    }

    protected override void DropObjects()
    {
        if (legacyEncoding && !OnTheLegacyEncodingDatabase) UseTheLegacyEncodingDatabase();
        Exec($"IF OBJECT_ID('dbo.{Prefix}_v') IS NOT NULL DROP VIEW dbo.{Prefix}_v; IF OBJECT_ID('dbo.{Prefix}_t') IS NOT NULL DROP TABLE dbo.{Prefix}_t;");
    }

    protected override void MakeTheIndexByHand() => Exec($"""
        CREATE INDEX {HandMade} ON dbo.{Prefix}_v (c DESC, a) INCLUDE (id) WITH (FILLFACTOR = 80);
        EXEC sp_addextendedproperty N'MS_Description', N'it''s mine', N'SCHEMA', N'dbo', N'VIEW', N'{Prefix}_v', N'INDEX', N'{HandMade}'
        """);
    protected override bool TheIndexIsThere(string name = HandMade) => Count($"SELECT COUNT(*) FROM sys.indexes WHERE name = '{name}'") == 1;
    protected override string TheIndexAsMade() => (string)Scalar($"""
        SELECT ISNULL((SELECT CONCAT(i.type_desc, ' ', i.fill_factor, ' ', CONVERT(NVARCHAR(100), ep.value),
                              (SELECT CONCAT(',', COL_NAME(ic.object_id, ic.column_id), ic.is_descending_key, ic.is_included_column) FROM sys.index_columns ic
                                WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id ORDER BY ic.index_column_id FOR XML PATH('')))
                         FROM sys.indexes i LEFT JOIN sys.extended_properties ep ON ep.class = 7 AND ep.major_id = i.object_id AND ep.minor_id = i.index_id
                        WHERE i.name = '{HandMade}'), '')
        """);

    protected override void RecordTheIndexForAnotherProduct() =>
        Exec($"EXEC sp_addextendedproperty N'ProductName', N'Another', N'SCHEMA', N'dbo', N'VIEW', N'{Prefix}_v', N'INDEX', N'{HandMade}'");

    protected override void ForgetWhoMadeTheIndexes() => Exec($"""
        DECLARE @sql NVARCHAR(MAX) = '';
        SELECT @sql = @sql + 'EXEC sp_dropextendedproperty ''ProductName'', ''SCHEMA'', ''dbo'', ''VIEW'', ''{Prefix}_v'', ''INDEX'', ' + CHAR(39) + i.name + CHAR(39) + ';'
          FROM sys.indexes i JOIN sys.extended_properties ep ON ep.class = 7 AND ep.major_id = i.object_id AND ep.minor_id = i.index_id AND ep.name = 'ProductName'
         WHERE i.object_id = OBJECT_ID('dbo.{Prefix}_v');
        EXEC(@sql);
        """);

    // A view holds one clustered index, so the one the package no longer names goes, whoever made it.
    [Test]
    public void AClusteredIndexDeclaredUnderAnotherName_TakesThePlaceOfTheOldOne()
    {
        DeployThenMakeTheIndexByHand();
        ForgetWhoMadeTheIndexes();
        var file = Directory.GetFiles(Path.Join(TemplateDir, "Indexed Views")).Single();
        File.WriteAllText(file, File.ReadAllText(file).Replace($"{Prefix}_cx", $"{Prefix}_other"));
        var summary = Run();

        Assert.Multiple(() =>
        {
            Assert.That((TheIndexIsThere($"{Prefix}_cx"), TheIndexIsThere($"{Prefix}_other"), TheIndexIsThere()), Is.EqualTo((false, true, true)));
            Assert.That(summary.SelectToken("objectChanges.details")!.Where(d => (string)d["action"] == "dropped").Select(d => (string)d["objectName"]),
                Is.EqualTo(new[] { $"[dbo].[{Prefix}_v].[{Prefix}_cx]" }));
            Assert.That(Log, Has.None.Contains("could not be made again"));
        });
    }

    // SQL Server drops every other index of a view before its clustered one.
    [Test]
    public void AChangedClusteredIndex_GetsTheIndexBack([Values] bool preventDrop)
    {
        DeployThenMakeTheIndexByHand();
        WriteView(clusteredKey: "id,a");
        AssertTheIndexComesBack(preventDrop);
    }
}
