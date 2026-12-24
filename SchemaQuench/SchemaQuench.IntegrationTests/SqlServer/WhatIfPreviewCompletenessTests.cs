// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

// --WhatIf and --Drift count the 'would' rows the table passes write. Each test here makes a change the real deploy
// applies, previews it, and asserts the preview counted it. Each also runs the real deploy afterwards and checks the
// catalog moved, so a green result cannot come from a change that was never a change.
[Category("SqlServer")]
public class WhatIfPreviewCompletenessTests : BaseTableQuenchTests
{
    private const string Product = "WhatIfPreviewCompleteness Tests";
    private static readonly string LedgerViewSuffix = DateTime.UtcNow.ToString("HHmmssfff");
    private static readonly string[] CountedActions = ["wouldCreate", "wouldModify", "wouldRename", "wouldRebuild", "wouldChange", "wouldDrop"];

    // G1a
    [Test]
    public void ANewComputedColumnOnAnExistingTable_IsListedByThePreview()
    {
        const string t = "WPC_G1a";
        Scenario([t], Table(t, Cols("[A]", "[B]")), Table(t, Cols("[A]", "[B]") + Computed("[Calc]", "[A]+[B]", false)),
            ["column"], [Row(t, "Calc")], $"SELECT CASE WHEN COL_LENGTH('dbo.{t}', 'Calc') IS NULL THEN 'absent' ELSE 'present' END",
            requiredActions: ["wouldCreate"], requireTwins: true, deployedActions: ["created"]);
    }

    // G1b
    [TestCase("[A]+[B]", false, "[A]*[B]", false, TestName = "AComputedColumnExpressionChange_IsListedByThePreview")]
    [TestCase("[A]+[B]", false, "[A]+[B]", true, TestName = "AComputedColumnPersistedToggle_IsListedByThePreview")]
    [TestCase(null, false, "[A]+[B]", false, TestName = "APhysicalColumnBecomingComputed_IsListedByThePreview")]
    public void AComputedColumnRedefinition_IsListedByThePreview(string beforeExpr, bool beforePersisted, string afterExpr, bool afterPersisted)
    {
        var t = "WPC_G1b" + (beforeExpr == null ? "Phys" : afterPersisted ? "Pers" : "Expr");
        var before = beforeExpr == null ? Cols("[A]", "[B]", "[Calc]") : Cols("[A]", "[B]") + Computed("[Calc]", beforeExpr, beforePersisted);
        Scenario([t], Table(t, before), Table(t, Cols("[A]", "[B]") + Computed("[Calc]", afterExpr, afterPersisted)),
            ["column"], [Row(t, "Calc")],
            $"SELECT ISNULL(cc.[definition], 'physical') + '|' + CAST(ISNULL(cc.is_persisted, 0) AS VARCHAR(1)) FROM sys.columns c LEFT JOIN sys.computed_columns cc ON cc.[object_id] = c.[object_id] AND cc.column_id = c.column_id WHERE c.[object_id] = OBJECT_ID('dbo.{t}') AND c.[name] = 'Calc'",
            requiredActions: ["wouldDrop", "wouldCreate"], requireTwins: true, deployedActions: ["dropped", "created"]);
    }

    // G2
    [Test]
    public void AnIdentityRemoval_IsListedByThePreview()
    {
        const string t = "WPC_G2i";
        static string Json(string seqType) => Table(t, Cols("[A]") + $$""", { "Name": "[Seq]", "DataType": "{{seqType}}", "Nullable": false }""");
        Scenario([t], Json("INT IDENTITY(1,1)"), Json("INT"),
            ["column"], [Row(t, "Seq")], $"SELECT CAST(COLUMNPROPERTY(OBJECT_ID('dbo.{t}'), 'Seq', 'IsIdentity') AS VARCHAR(5))",
            requiredActions: ["wouldModify"], requireTwins: true, deployedActions: ["modified"]);
    }

    // G2b: a column of a character alias type keeps its type's collation; SQL Server refuses COLLATE on an alias type. A declared
    // Collation is what extraction writes when the type's collation differs from the database's.
    [TestCase(null, TestName = "ANullabilityChangeOnAnAliasTypeColumn_IsApplied")]
    [TestCase("Latin1_General_BIN", TestName = "ANullabilityChangeOnAnAliasTypeColumnDeclaringACollation_IsApplied")]
    public void ANullabilityChangeOnAnAliasTypeColumn_IsApplied(string collation)
    {
        var t = collation == null ? "WPC_G2bType" : "WPC_G2bColl";
        var declared = collation == null ? "" : $", \"Collation\": \"{collation}\"";
        string Json(bool nullable) => Table(t, Cols("[A]") + $$""", { "Name": "[Code]", "DataType": "[dbo].[WPC_Code]", "Nullable": {{(nullable ? "true" : "false")}}{{declared}} }""");
        Scenario([t], Json(true), Json(false),
            ["column"], [Row(t, "Code")], $"SELECT CAST(COLUMNPROPERTY(OBJECT_ID('dbo.{t}'), 'Code', 'AllowsNull') AS VARCHAR(5))",
            setup: cmd => Exec(cmd, "IF TYPE_ID('dbo.WPC_Code') IS NULL CREATE TYPE [dbo].[WPC_Code] FROM VARCHAR(10) NULL"),
            cleanup: cmd => Exec(cmd, "IF TYPE_ID('dbo.WPC_Code') IS NOT NULL DROP TYPE [dbo].[WPC_Code]"),
            requiredActions: ["wouldModify"], requireTwins: true, deployedActions: ["modified"]);
    }

    // G2c: two user-defined types whose names differ only in where the dot sits are two types; a column moved from one to the
    // other is a change.
    [Test]
    public void AColumnMovedBetweenTwoTypesSpelledAlike_IsAChange()
    {
        const string t = "WPC_G2c";
        static string Json(string type) => Table(t, Cols("[A]") + $$""", { "Name": "[Code]", "DataType": "{{type}}", "Nullable": true }""");
        Scenario([t], Json("[wpc_a].[b.c]"), Json("[wpc_a.b].[c]"),
            ["column"], [Row(t, "Code")],
            $"SELECT SCHEMA_NAME(ty.schema_id) + '|' + ty.[name] FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id WHERE c.[object_id] = OBJECT_ID('dbo.{t}') AND c.[name] = 'Code'",
            setup: cmd => Exec(cmd, "IF SCHEMA_ID('wpc_a') IS NULL EXEC('CREATE SCHEMA [wpc_a]'); IF SCHEMA_ID('wpc_a.b') IS NULL EXEC('CREATE SCHEMA [wpc_a.b]');" +
                                    "IF TYPE_ID('[wpc_a].[b.c]') IS NULL CREATE TYPE [wpc_a].[b.c] FROM INT NULL; IF TYPE_ID('[wpc_a.b].[c]') IS NULL CREATE TYPE [wpc_a.b].[c] FROM INT NULL;"),
            cleanup: cmd => Exec(cmd, "IF TYPE_ID('[wpc_a].[b.c]') IS NOT NULL DROP TYPE [wpc_a].[b.c]; IF TYPE_ID('[wpc_a.b].[c]') IS NOT NULL DROP TYPE [wpc_a.b].[c];" +
                                      "IF SCHEMA_ID('wpc_a') IS NOT NULL EXEC('DROP SCHEMA [wpc_a]'); IF SCHEMA_ID('wpc_a.b') IS NOT NULL EXEC('DROP SCHEMA [wpc_a.b]');"),
            requiredActions: ["wouldModify"], requireTwins: true, deployedActions: ["modified"]);
    }

    // G3
    [Test]
    public void ADefaultExpressionChange_IsListedByThePreview()
    {
        const string t = "WPC_G3";
        static string Json(string dflt) => Table(t, Cols("[A]") + $$""", { "Name": "[Status]", "DataType": "INT", "Nullable": false, "Default": "{{dflt}}" }""");
        Scenario([t], Json("0"), Json("1"),
            ["constraint", "column"], [Row(t, "Status") + " (default)"],
            $"SELECT ISNULL((SELECT dc.[definition] FROM sys.default_constraints dc WHERE dc.parent_object_id = OBJECT_ID('dbo.{t}') AND COL_NAME(dc.parent_object_id, dc.parent_column_id) = 'Status'), 'none')",
            requiredActions: ["wouldDrop", "wouldCreate"], requireTwins: true, deployedActions: ["dropped", "created"]);
    }

    // G4
    [Test]
    public void AStatisticWhoseColumnsChange_IsListedByThePreview()
    {
        const string t = "WPC_G4";
        static string Json(string columns) => Table(t, Cols("[A]", "[B]"), $$""", "Statistics": [ { "Name": "[ST_WPC_G4]", "Columns": "{{columns}}" } ]""");
        Scenario([t], Json("[A]"), Json("[A],[B]"), ["statistic"], [Row(t, "ST_WPC_G4")], StatColumnsProbe(t, "ST_WPC_G4"),
            requiredActions: ["wouldDrop", "wouldCreate"], requireTwins: true, deployedActions: ["dropped", "created"]);
    }

    // G5
    [Test]
    public void AStatisticRemovedFromTheProduct_IsListedByThePreview()
    {
        const string t = "WPC_G5";
        Scenario([t], Table(t, Cols("[A]"), """, "Statistics": [ { "Name": "[ST_WPC_G5]", "Columns": "[A]" } ]"""), Table(t, Cols("[A]")),
            ["statistic"], [Row(t, "ST_WPC_G5")], StatColumnsProbe(t, "ST_WPC_G5"), requiredActions: ["wouldDrop"], requireTwins: true, deployedActions: ["dropped"]);
    }

    // G6
    [TestCase("[Title],[Body]", TestName = "AFullTextIndexColumnChange_IsListedByThePreview")]
    [TestCase(null, TestName = "AFullTextIndexRemovedFromTheProduct_IsListedByThePreview")]
    public void AFullTextIndexChange_IsListedByThePreview(string changedColumns)
    {
        var t = changedColumns == null ? "WPC_G6Drop" : "WPC_G6Alter";
        const string catalog = "WPC_FTCatalog";
        using (var probe = Open())
        {
            probe.CommandText = "SELECT CAST(FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') AS INT)";
            if (Convert.ToInt32(probe.ExecuteScalar()) != 1) Assert.Ignore("Full-text search is not installed on this SQL Server.");
        }
        string Json(string columns) => Table(t, Cols("[A]") + """, { "Name": "[Title]", "DataType": "VARCHAR(200)", "Nullable": true }, { "Name": "[Body]", "DataType": "VARCHAR(200)", "Nullable": true }""",
            ", \"Indexes\": [ { \"Name\": \"[UDX_WPC_G6]\", \"IndexColumns\": \"[Id]\", \"Unique\": true } ]" +
            (columns == null ? "" : $$""", "FullTextIndex": { "FullTextCatalog": "[{{catalog}}]", "KeyIndex": "[UDX_WPC_G6]", "Columns": "{{columns}}", "ChangeTracking": "OFF" }"""));
        Scenario([t], Json("[Title]"), Json(changedColumns), ["fullTextIndex"], [Row(t)],
            $"SELECT ISNULL((SELECT STRING_AGG(COL_NAME(ic.[object_id], ic.column_id), ',') WITHIN GROUP (ORDER BY COL_NAME(ic.[object_id], ic.column_id)) FROM sys.fulltext_index_columns ic WHERE ic.[object_id] = OBJECT_ID('dbo.{t}')), 'none')",
            setup: cmd => Exec(cmd, $"IF NOT EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE [name] = '{catalog}') CREATE FULLTEXT CATALOG [{catalog}]"),
            cleanup: cmd => Exec(cmd, $"IF EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE [name] = '{catalog}') DROP FULLTEXT CATALOG [{catalog}]"),
            requiredActions: changedColumns == null ? ["wouldDrop"] : ["wouldDrop", "wouldCreate"],
            requireTwins: true, deployedActions: changedColumns == null ? ["dropped"] : ["dropped", "created"]);
    }

    // G7
    [Test]
    public void AnIndexRename_IsListedByThePreview()
    {
        const string t = "WPC_G7";
        static string Json(string name) => Table(t, Cols("[A]", "[B]"), $$""", "Indexes": [ { "Name": "[{{name}}]", "IndexColumns": "[B]" } ]""");
        Scenario([t], Json("IX_WPC_G7_Old"), Json("IX_WPC_G7_New"), ["index"], [Row(t, "IX_WPC_G7_New")], IndexNamesProbe(t),
            requiredActions: ["wouldRename"], requireTwins: true, deployedActions: ["renamed"]);
    }

    // G8
    [Test]
    public void AnIndexFillFactorChange_IsListedByThePreview()
    {
        const string t = "WPC_G8";
        static string Json(int fill) => Table(t, Cols("[A]", "[B]"), $$""", "Indexes": [ { "Name": "[IX_WPC_G8]", "IndexColumns": "[B]", "FillFactor": {{fill}}, "UpdateFillFactor": true } ]""");
        Scenario([t], Json(90), Json(80), ["index"], [Row(t, "IX_WPC_G8")],
            $"SELECT CAST(fill_factor AS VARCHAR(5)) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.{t}') AND [name] = 'IX_WPC_G8'",
            requiredActions: ["wouldModify"], requireTwins: true, deployedActions: ["modified"]);
    }

    // G9
    [Test]
    public void AnIndexXmlCompressionChange_IsListedByThePreview()
    {
        const string t = "WPC_G9i";
        using (var probe = Open())
        {
            probe.CommandText = "SELECT COUNT(*) FROM sys.all_columns WHERE [object_id] = OBJECT_ID('sys.partitions') AND [name] = 'xml_compression'";
            if (Convert.ToInt32(probe.ExecuteScalar()) == 0) Assert.Ignore("This server cannot report sys.partitions.xml_compression (SQL Server 2022 CU26+ / 2025).");
        }
        static string Json(bool on) => Table(t, Cols("[A]", "[B]") + """, { "Name": "[Doc]", "DataType": "XML", "Nullable": true }""",
            $$""", "Indexes": [ { "Name": "[IX_WPC_G9]", "IndexColumns": "[B]", "XmlCompression": {{(on ? "true" : "false")}} } ]""");
        Scenario([t], Json(false), Json(true), ["index"], [Row(t, "IX_WPC_G9")],
            $"EXEC('SELECT CAST(MAX(CAST(p.xml_compression AS INT)) AS VARCHAR(5)) FROM sys.partitions p JOIN sys.indexes i ON i.[object_id] = p.[object_id] AND i.index_id = p.index_id WHERE i.[object_id] = OBJECT_ID(''dbo.{t}'') AND i.[name] = ''IX_WPC_G9''')",
            requiredActions: ["wouldModify"], requireTwins: true, deployedActions: ["modified"]);
    }

    // G9b: a table's XmlCompression rebuilds the table, which takes its clustered index with it; the preview lists what the
    // deploy changes and nothing it does not.
    [Test]
    public void ATableXmlCompressionChange_IsListedByThePreview()
    {
        const string t = "WPC_G9b";
        using (var probe = Open())
        {
            probe.CommandText = "SELECT COUNT(*) FROM sys.all_columns WHERE [object_id] = OBJECT_ID('sys.partitions') AND [name] = 'xml_compression'";
            if (Convert.ToInt32(probe.ExecuteScalar()) == 0) Assert.Ignore("This server cannot report sys.partitions.xml_compression (SQL Server 2022 CU26+ / 2025).");
        }
        static string Json(bool on) => Table(t, Cols("[A]") + """, { "Name": "[Doc]", "DataType": "XML", "Nullable": true }""",
            $$""", "XmlCompression": {{(on ? "true" : "false")}}, "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Clustered": true, "IndexColumns": "[Id]" } ]""");
        Scenario([t], Json(false), Json(true), ["table"], [Row(t)],
            $"EXEC('SELECT CAST(MAX(CAST(p.xml_compression AS INT)) AS VARCHAR(5)) FROM sys.partitions p WHERE p.[object_id] = OBJECT_ID(''dbo.{t}'') AND p.index_id IN (0, 1)')",
            requiredActions: ["wouldModify"], requireTwins: true, deployedActions: ["modified"]);
    }

    // G10
    [Test]
    public void AClusteredIndexDisplacedByTheDeclaredOne_IsListedByThePreview()
    {
        const string t = "WPC_G10";
        var baseline = Table(t, Cols("[A]", "[B]"));
        var changed = Table(t, Cols("[A]", "[B]"), """, "Indexes": [ { "Name": "[CIX_WPC_G10_Declared]", "IndexColumns": "[A]", "Clustered": true } ]""");
        Scenario([t], baseline, changed, ["index", "constraint"], [Row(t, "CIX_WPC_G10_Rogue")],
            $"SELECT ISNULL((SELECT [name] FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.{t}') AND [type] = 1), 'heap')",
            afterBaseline: cmd => Exec(cmd, $"CREATE CLUSTERED INDEX [CIX_WPC_G10_Rogue] ON dbo.{t} ([B])"),
            requiredActions: ["wouldDrop"], requireTwins: true, deployedActions: ["dropped"]);
    }

    // G11
    [Test]
    public void ANewColumnOnASystemVersionedTable_IsListedByThePreview()
    {
        const string t = "WPC_G11";
        static string Json(string extra) => Table(t, Cols("[A]") + extra,
            $$""", "IsTemporal": true, "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Clustered": true, "IndexColumns": "[Id]" } ]""");
        Scenario([t], Json(""), Json(""", { "Name": "[Extra]", "DataType": "INT", "Nullable": true }"""),
            ["column"], [Row(t, "Extra")], $"SELECT CASE WHEN COL_LENGTH('dbo.{t}', 'Extra') IS NULL THEN 'absent' ELSE 'present' END",
            requiredActions: ["wouldCreate"], requireTwins: true, deployedActions: ["created"]);
    }

    // G12
    [Test]
    public void ALedgerViewRename_IsListedByThePreview()
    {
        const string t = "WPC_G12";
        using (var probe = Open())
        {
            probe.CommandText = "SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))";
            if (Convert.ToInt32(probe.ExecuteScalar()) < 16) Assert.Ignore("Ledger tables need SQL Server 2022 (major 16).");
        }
        static string Json(string view) => Table(t, Cols("[A]"),
            $$""", "Ledger": "Updatable", "LedgerView": { "Name": "[{{view}}]" }, "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Clustered": true, "IndexColumns": "[Id]" } ]""");
        Scenario([t], Json($"WPC_G12_ViewA_{LedgerViewSuffix}"), Json($"WPC_G12_ViewB_{LedgerViewSuffix}"), ["view", "table"], [$"dbo.WPC_G12_ViewB_{LedgerViewSuffix}"],
            $"EXEC('SELECT OBJECT_NAME(ledger_view_id) FROM sys.tables WHERE [object_id] = OBJECT_ID(''dbo.{t}'')')",
            requiredActions: ["wouldModify"], requireTwins: true, deployedActions: ["modified"]);
    }

    // D1
    [Test]
    public void AChangedCheckExpression_IsPreviewedAsADropAndACreate()
    {
        const string t = "WPC_D1";
        static string Json(string expr) => Table(t, Cols("[Qty]"), $$""", "CheckConstraints": [ { "Name": "[CK_WPC_D1]", "Expression": "{{expr}}" } ]""");
        Scenario([t], Json("[Qty] <= 10"), Json("[Qty] <= 20"), ["constraint"], [Row(t, "CK_WPC_D1")],
            $"SELECT [definition] FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('dbo.{t}') AND [name] = 'CK_WPC_D1'",
            requiredActions: ["wouldDrop", "wouldCreate"], requireTwins: true, deployedActions: ["dropped", "created"]);
    }

    // D2
    [Test]
    public void AChangedForeignKey_IsPreviewedAsADropAndACreate()
    {
        const string child = "WPC_D2_Child";
        const string parent = "WPC_D2_Parent";
        var parentJson = Table(parent, "", $$""", "Indexes": [ { "Name": "[PK_{{parent}}]", "PrimaryKey": true, "IndexColumns": "[Id]" } ]""");
        string Json(string action) => "[" + Strip(parentJson) + "," + Strip(Table(child, Cols("[ParentId]"),
            $$""", "ForeignKeys": [ { "Name": "[FK_WPC_D2]", "Columns": "[ParentId]", "RelatedTable": "[{{parent}}]", "RelatedTableSchema": "[dbo]", "RelatedColumns": "[Id]", "DeleteAction": "{{action}}" } ]""")) + "]";
        Scenario([child, parent], Json("NO ACTION"), Json("CASCADE"), ["foreignKey"], [Row(child, "FK_WPC_D2")],
            "SELECT delete_referential_action_desc FROM sys.foreign_keys WHERE [name] = 'FK_WPC_D2'",
            requiredActions: ["wouldDrop", "wouldCreate"], requireTwins: true, deployedActions: ["dropped", "created"]);
    }

    // G14: sp_rename carries a primary XML index's secondaries over, so renaming it rebuilds nothing; the other index is
    // the same object, by its internal table, before and after.
    [TestCase(true, false, false, TestName = "APrimaryXmlIndexRename_IsListedByThePreview")]
    [TestCase(false, false, false, TestName = "ASecondaryXmlIndexRename_IsListedByThePreview")]
    [TestCase(true, true, false, TestName = "APrimaryXmlIndexRename_IsListedByTheIndexOnlyPreview")]
    [TestCase(false, true, false, TestName = "ASecondaryXmlIndexRename_IsListedByTheIndexOnlyPreview")]
    [TestCase(true, true, true, TestName = "APrimaryXmlIndexRename_IsListedByTheXmlIndexOnlyPreview")]
    public void AnXmlIndexRename_IsListedByThePreview(bool renamePrimary, bool indexOnly, bool xmlTier)
    {
        var t = (indexOnly ? "WPC_IO4" : "WPC_G14") + (renamePrimary ? "Prim" : "Sec");
        string Json(string primary, string secondary) => Table(t, Cols("[A]") + """, { "Name": "[Doc]", "DataType": "XML", "Nullable": true }""",
            $$"""
            , "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Clustered": true, "IndexColumns": "[Id]" } ],
              "XmlIndexes": [ { "Name": "[{{primary}}]", "Column": "[Doc]", "IsPrimary": true },
                              { "Name": "[{{secondary}}]", "Column": "[Doc]", "IsPrimary": false, "PrimaryIndex": "[{{primary}}]", "SecondaryIndexType": "PATH" } ]
            """);
        var (primary, secondary) = ($"XI_{t}_P", $"XI_{t}_S");
        var (oldName, newName) = renamePrimary ? (primary + "_Old", primary + "_New") : (secondary + "_Old", secondary + "_New");
        var untouched = renamePrimary ? secondary : primary;
        Scenario([t], renamePrimary ? Json(oldName, secondary) : Json(primary, oldName),
            renamePrimary ? Json(newName, secondary) : Json(primary, newName),
            ["xmlIndex"], [Row(t, newName)],
            $"SELECT ISNULL((SELECT STRING_AGG([name], ',') WITHIN GROUP (ORDER BY [name]) FROM sys.xml_indexes WHERE [object_id] = OBJECT_ID('dbo.{t}')), 'none')",
            requiredActions: ["wouldRename"], deployedActions: ["renamed"], detailFragment: $"[{oldName}]", requireTwins: true,
            indexOnly: indexOnly, xmlTier: xmlTier,
            exactDeploy: [$"xmlIndex | [dbo].[{t}].[{newName}] | renamed"],
            stableSql: XmlIndexIdentityProbe(t, untouched),
            deployedReads: [($"SELECT p.[name] FROM sys.xml_indexes s JOIN sys.xml_indexes p ON p.[object_id] = s.[object_id] AND p.index_id = s.using_xml_index_id WHERE s.[object_id] = OBJECT_ID('dbo.{t}') AND s.[name] = '{(renamePrimary ? secondary : newName)}'",
                             renamePrimary ? newName : primary)]);
    }

    // IO1-IO3: the index-only path (a template's IndexOnlyTableQuenches) records the index changes the table quench does.
    [TestCase(false, TestName = "AnIndexRename_IsListedByTheIndexOnlyPreview")]
    [TestCase(true, TestName = "AnIndexRename_IsListedByTheXmlIndexOnlyPreview")]
    public void AnIndexRename_IsListedByTheIndexOnlyPreview(bool xmlTier)
    {
        const string t = "WPC_IO1i";
        static string Json(string name) => Table(t, Cols("[A]", "[B]"), $$""", "Indexes": [ { "Name": "[{{name}}]", "IndexColumns": "[B]" } ]""");
        Scenario([t], Json("IX_WPC_IO1_Old"), Json("IX_WPC_IO1_New"), ["index"], [Row(t, "IX_WPC_IO1_New")], IndexNamesProbe(t),
            requiredActions: ["wouldRename"], deployedActions: ["renamed"], detailFragment: "[IX_WPC_IO1_Old]", requireTwins: true,
            indexOnly: true, xmlTier: xmlTier, alone: !xmlTier, exactDeploy: [$"index | [dbo].[{t}].[IX_WPC_IO1_New] | renamed"]);
    }

    [TestCase(false, TestName = "AnIndexFillFactorChange_IsListedByTheIndexOnlyPreview")]
    [TestCase(true, TestName = "AnIndexFillFactorChange_IsListedByTheXmlIndexOnlyPreview")]
    public void AnIndexFillFactorChange_IsListedByTheIndexOnlyPreview(bool xmlTier)
    {
        const string t = "WPC_IO2";
        static string Json(int fill) => Table(t, Cols("[A]", "[B]"), $$""", "Indexes": [ { "Name": "[IX_WPC_IO2]", "IndexColumns": "[B]", "FillFactor": {{fill}}, "UpdateFillFactor": true } ]""");
        Scenario([t], Json(90), Json(80), ["index"], [Row(t, "IX_WPC_IO2")],
            $"SELECT CAST(fill_factor AS VARCHAR(5)) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.{t}') AND [name] = 'IX_WPC_IO2'",
            requiredActions: ["wouldModify"], deployedActions: ["modified"], requireTwins: true,
            indexOnly: true, xmlTier: xmlTier, alone: !xmlTier, exactDeploy: [$"index | [dbo].[{t}].[IX_WPC_IO2] | modified"]);
    }

    [TestCase(false, TestName = "AChangedIndex_IsPreviewedAsADropAndACreateByTheIndexOnlyPreview")]
    [TestCase(true, TestName = "AChangedIndex_IsPreviewedAsADropAndACreateByTheXmlIndexOnlyPreview")]
    public void AChangedIndex_IsPreviewedAsADropAndACreateByTheIndexOnlyPreview(bool xmlTier)
    {
        const string t = "WPC_IO3";
        static string Json(string columns) => Table(t, Cols("[A]", "[B]"), $$""", "Indexes": [ { "Name": "[IX_WPC_IO3]", "IndexColumns": "{{columns}}" } ]""");
        Scenario([t], Json("[B]"), Json("[A],[B]"), ["index"], [Row(t, "IX_WPC_IO3")],
            $"SELECT CAST(COUNT(*) AS VARCHAR(5)) FROM sys.index_columns ic JOIN sys.indexes i ON i.[object_id] = ic.[object_id] AND i.index_id = ic.index_id WHERE i.[object_id] = OBJECT_ID('dbo.{t}') AND i.[name] = 'IX_WPC_IO3'",
            requiredActions: ["wouldDrop", "wouldCreate"], deployedActions: ["dropped", "created"], requireTwins: true,
            indexOnly: true, xmlTier: xmlTier, exactDeploy: [$"index | [dbo].[{t}].[IX_WPC_IO3] | dropped", $"index | [dbo].[{t}].[IX_WPC_IO3] | created"]);
    }

    // IO5: a changed XML index is dropped and re-created; both rows are xmlIndex, so the summary counts them as one kind.
    [TestCase(false, false, TestName = "AChangedXmlIndex_IsPreviewedAsADropAndACreate")]
    [TestCase(true, false, TestName = "AChangedXmlIndex_IsPreviewedAsADropAndACreateByTheIndexOnlyPreview")]
    [TestCase(true, true, TestName = "AChangedXmlIndex_IsPreviewedAsADropAndACreateByTheXmlIndexOnlyPreview")]
    public void AChangedXmlIndex_IsPreviewedAsADropAndACreate(bool indexOnly, bool xmlTier)
    {
        var t = indexOnly ? "WPC_IO5" : "WPC_G15";
        string Json(string kind) => Table(t, Cols("[A]") + """, { "Name": "[Doc]", "DataType": "XML", "Nullable": true }""",
            $$"""
            , "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Clustered": true, "IndexColumns": "[Id]" } ],
              "XmlIndexes": [ { "Name": "[XI_{{t}}_P]", "Column": "[Doc]", "IsPrimary": true },
                              { "Name": "[XI_{{t}}_S]", "Column": "[Doc]", "IsPrimary": false, "PrimaryIndex": "[XI_{{t}}_P]", "SecondaryIndexType": "{{kind}}" } ]
            """);
        Scenario([t], Json("PATH"), Json("VALUE"), ["xmlIndex", "index"], [Row(t, $"XI_{t}_S")],
            $"SELECT secondary_type_desc FROM sys.xml_indexes WHERE [object_id] = OBJECT_ID('dbo.{t}') AND [name] = 'XI_{t}_S'",
            requiredActions: ["wouldDrop", "wouldCreate"], deployedActions: ["dropped", "created"], requireTwins: true,
            indexOnly: indexOnly, xmlTier: xmlTier,
            exactDeploy: [$"xmlIndex | [dbo].[{t}].[XI_{t}_S] | dropped", $"xmlIndex | [dbo].[{t}].[XI_{t}_S] | created"],
            stableSql: XmlIndexIdentityProbe(t, $"XI_{t}_P"));
    }

    // IO5: an XML index's compression is part of its definition, so changing it re-creates the index.
    [TestCase(false, TestName = "AnXmlIndexCompressionChange_IsListedByTheIndexOnlyPreview")]
    [TestCase(true, TestName = "AnXmlIndexCompressionChange_IsListedByTheXmlIndexOnlyPreview")]
    public void AnXmlIndexCompressionChange_IsListedByTheIndexOnlyPreview(bool xmlTier)
    {
        const string t = "WPC_IO6";
        using (var probe = Open())
        {
            probe.CommandText = "SELECT COUNT(*) FROM sys.all_columns WHERE [object_id] = OBJECT_ID('sys.partitions') AND [name] = 'xml_compression'";
            if (Convert.ToInt32(probe.ExecuteScalar()) == 0) Assert.Ignore("This server cannot report sys.partitions.xml_compression (SQL Server 2022 CU26+ / 2025).");
        }
        static string Json(bool on) => Table(t, Cols("[A]") + """, { "Name": "[Doc]", "DataType": "XML", "Nullable": true }""",
            $$"""
            , "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Clustered": true, "IndexColumns": "[Id]" } ],
              "XmlIndexes": [ { "Name": "[XI_{{t}}]", "Column": "[Doc]", "IsPrimary": true, "XmlCompression": {{(on ? "true" : "false")}} } ]
            """);
        Scenario([t], Json(false), Json(true), ["xmlIndex", "index"], [Row(t, $"XI_{t}")],
            $"EXEC('SELECT CAST(MAX(CAST(p.xml_compression AS INT)) AS VARCHAR(5)) FROM sys.internal_tables it JOIN sys.indexes xsi ON xsi.[object_id] = it.[object_id] AND xsi.[name] = ''XI_{t}'' JOIN sys.partitions p ON p.[object_id] = xsi.[object_id] AND p.index_id = xsi.index_id WHERE it.parent_object_id = OBJECT_ID(''dbo.{t}'')')",
            requiredActions: ["wouldDrop", "wouldCreate"], deployedActions: ["dropped", "created"], requireTwins: true,
            indexOnly: true, xmlTier: xmlTier,
            exactDeploy: [$"xmlIndex | [dbo].[{t}].[XI_{t}] | dropped", $"xmlIndex | [dbo].[{t}].[XI_{t}] | created"]);
    }

    // IO7: index-only mode re-creates a statistic whose definition changed. A statistic the package no longer declares
    // stays: by-absence removal of statistics belongs to the full quench.
    [TestCase(false, TestName = "AStatisticWhoseColumnsChange_IsListedByTheIndexOnlyPreview")]
    [TestCase(true, TestName = "AStatisticWhoseColumnsChange_IsListedByTheXmlIndexOnlyPreview")]
    public void AStatisticWhoseColumnsChange_IsListedByTheIndexOnlyPreview(bool xmlTier)
    {
        const string t = "WPC_IO7";
        static string Json(string columns) => Table(t, Cols("[A]", "[B]"), $$""", "Statistics": [ { "Name": "[ST_WPC_IO7]", "Columns": "{{columns}}" } ]""");
        Scenario([t], Json("[A]"), Json("[A],[B]"), ["statistic"], [Row(t, "ST_WPC_IO7")], StatColumnsProbe(t, "ST_WPC_IO7"),
            requiredActions: ["wouldDrop", "wouldCreate"], deployedActions: ["dropped", "created"], requireTwins: true,
            indexOnly: true, xmlTier: xmlTier,
            exactDeploy: [$"statistic | [dbo].[{t}].[ST_WPC_IO7] | dropped", $"statistic | [dbo].[{t}].[ST_WPC_IO7] | created"]);
    }

    // IO8
    [TestCase(false, TestName = "AClusteredIndexDisplacedByTheDeclaredOne_IsListedByTheIndexOnlyPreview")]
    [TestCase(true, TestName = "AClusteredIndexDisplacedByTheDeclaredOne_IsListedByTheXmlIndexOnlyPreview")]
    public void AClusteredIndexDisplacedByTheDeclaredOne_IsListedByTheIndexOnlyPreview(bool xmlTier)
    {
        const string t = "WPC_IO8";
        var baseline = Table(t, Cols("[A]", "[B]"));
        var changed = Table(t, Cols("[A]", "[B]"), """, "Indexes": [ { "Name": "[CIX_WPC_IO8_Declared]", "IndexColumns": "[A]", "Clustered": true } ]""");
        Scenario([t], baseline, changed, ["index", "constraint"], [Row(t, "CIX_WPC_IO8_Rogue"), Row(t, "CIX_WPC_IO8_Declared")],
            $"SELECT ISNULL((SELECT [name] FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.{t}') AND [type] = 1), 'heap')",
            afterBaseline: cmd => Exec(cmd, $"CREATE CLUSTERED INDEX [CIX_WPC_IO8_Rogue] ON dbo.{t} ([B])"),
            requiredActions: ["wouldDrop", "wouldCreate"], deployedActions: ["dropped", "created"], requireTwins: true,
            indexOnly: true, xmlTier: xmlTier,
            exactDeploy: [$"index | [dbo].[{t}].[CIX_WPC_IO8_Rogue] | dropped", $"index | [dbo].[{t}].[CIX_WPC_IO8_Declared] | created"]);
    }

    // IO10
    [TestCase(false, TestName = "ANewSpatialIndex_IsListedByTheIndexOnlyPreview")]
    [TestCase(true, TestName = "ANewSpatialIndex_IsListedByTheXmlIndexOnlyPreview")]
    public void ANewSpatialIndex_IsListedByTheIndexOnlyPreview(bool xmlTier)
    {
        const string t = "WPC_IO10";
        static string Json(string spatial) => Table(t, """, { "Name": "[Geo]", "DataType": "GEOGRAPHY", "Nullable": true }""",
            $$""", "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Clustered": true, "IndexColumns": "[Id]" } ]{{spatial}}""");
        Scenario([t], Json(""), Json($$""", "SpatialIndexes": [ { "Name": "[SX_{{t}}]", "Column": "[Geo]" } ]"""), ["index"], [Row(t, $"SX_{t}")],
            $"SELECT CAST(COUNT(*) AS VARCHAR(5)) FROM sys.spatial_indexes WHERE [object_id] = OBJECT_ID('dbo.{t}')",
            requiredActions: ["wouldCreate"], deployedActions: ["created"], requireTwins: true,
            indexOnly: true, xmlTier: xmlTier, alone: !xmlTier, exactDeploy: [$"index | [dbo].[{t}].[SX_{t}] | created"]);
    }

    // IO11: a changed spatial index is dropped and re-created, and the preview lists both, as it does for an XML index.
    [TestCase(false, false, TestName = "AChangedSpatialIndex_IsPreviewedAsADropAndACreate")]
    [TestCase(true, false, TestName = "AChangedSpatialIndex_IsPreviewedAsADropAndACreateByTheIndexOnlyPreview")]
    [TestCase(true, true, TestName = "AChangedSpatialIndex_IsPreviewedAsADropAndACreateByTheXmlIndexOnlyPreview")]
    public void AChangedSpatialIndex_IsPreviewedAsADropAndACreate(bool indexOnly, bool xmlTier)
    {
        var t = indexOnly ? "WPC_IO11" : "WPC_G16";
        string Json(int cells) => Table(t, """, { "Name": "[Geo]", "DataType": "GEOGRAPHY", "Nullable": true }""",
            $$""", "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Clustered": true, "IndexColumns": "[Id]" } ], "SpatialIndexes": [ { "Name": "[SX_{{t}}]", "Column": "[Geo]", "CellsPerObject": {{cells}} } ]""");
        Scenario([t], Json(16), Json(32), ["index"], [Row(t, $"SX_{t}")],
            $"SELECT CAST(tz.cells_per_object AS VARCHAR(5)) FROM sys.spatial_index_tessellations tz JOIN sys.indexes i ON i.[object_id] = tz.[object_id] AND i.index_id = tz.index_id WHERE i.[object_id] = OBJECT_ID('dbo.{t}') AND i.[name] = 'SX_{t}'",
            requiredActions: ["wouldDrop", "wouldCreate"], deployedActions: ["dropped", "created"], requireTwins: true,
            indexOnly: indexOnly, xmlTier: xmlTier,
            exactDeploy: [$"index | [dbo].[{t}].[SX_{t}] | dropped", $"index | [dbo].[{t}].[SX_{t}] | created"]);
    }

    // A changed JSON index is dropped and re-created like a spatial one, and the preview lists both. SQL Server 2025.
    [TestCase(false, false, TestName = "AChangedJsonIndex_IsPreviewedAsADropAndACreate")]
    [TestCase(true, false, TestName = "AChangedJsonIndex_IsPreviewedAsADropAndACreateByTheIndexOnlyPreview")]
    [TestCase(true, true, TestName = "AChangedJsonIndex_IsPreviewedAsADropAndACreateByTheXmlIndexOnlyPreview")]
    public void AChangedJsonIndex_IsPreviewedAsADropAndACreate(bool indexOnly, bool xmlTier)
    {
        using (var probe = Open())
        {
            probe.CommandText = "SELECT CASE WHEN OBJECT_ID('sys.json_indexes') IS NULL THEN 0 ELSE 1 END";
            if (Convert.ToInt32(probe.ExecuteScalar()) == 0) Assert.Ignore("JSON indexes need SQL Server 2025.");
        }
        var t = indexOnly ? "WPC_IOJ" : "WPC_GJ";
        string Json(string paths) => Table(t, """, { "Name": "[Doc]", "DataType": "JSON", "Nullable": true }""",
            $$""", "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Clustered": true, "IndexColumns": "[Id]" } ], "JsonIndexes": [ { "Name": "[JX_{{t}}]", "Column": "[Doc]", "Paths": [ {{paths}} ] } ]""");
        Scenario([t], Json("\"$.a\""), Json("\"$.a\", \"$.b\""), ["index"], [Row(t, $"JX_{t}")],
            $"SELECT CAST(COUNT(*) AS VARCHAR(5)) FROM sys.json_index_paths WHERE [object_id] = OBJECT_ID('dbo.{t}')",
            requiredActions: ["wouldDrop", "wouldCreate"], deployedActions: ["dropped", "created"], requireTwins: true,
            indexOnly: indexOnly, xmlTier: xmlTier,
            exactDeploy: [$"index | [dbo].[{t}].[JX_{t}] | dropped", $"index | [dbo].[{t}].[JX_{t}] | created"]);
    }

    // IO12: a regular index's XML compression is rebuilt in place, as the table quench does.
    [TestCase(false, TestName = "AnIndexXmlCompressionChange_IsListedByTheIndexOnlyPreview")]
    [TestCase(true, TestName = "AnIndexXmlCompressionChange_IsListedByTheXmlIndexOnlyPreview")]
    public void AnIndexXmlCompressionChange_IsListedByTheIndexOnlyPreview(bool xmlTier)
    {
        const string t = "WPC_IO12";
        using (var probe = Open())
        {
            probe.CommandText = "SELECT COUNT(*) FROM sys.all_columns WHERE [object_id] = OBJECT_ID('sys.partitions') AND [name] = 'xml_compression'";
            if (Convert.ToInt32(probe.ExecuteScalar()) == 0) Assert.Ignore("This server cannot report sys.partitions.xml_compression (SQL Server 2022 CU26+ / 2025).");
        }
        static string Json(bool on) => Table(t, Cols("[A]", "[B]") + """, { "Name": "[Doc]", "DataType": "XML", "Nullable": true }""",
            $$""", "Indexes": [ { "Name": "[IX_WPC_IO12]", "IndexColumns": "[B]", "XmlCompression": {{(on ? "true" : "false")}} } ]""");
        Scenario([t], Json(false), Json(true), ["index"], [Row(t, "IX_WPC_IO12")],
            $"EXEC('SELECT CAST(MAX(CAST(p.xml_compression AS INT)) AS VARCHAR(5)) FROM sys.partitions p JOIN sys.indexes i ON i.[object_id] = p.[object_id] AND i.index_id = p.index_id WHERE i.[object_id] = OBJECT_ID(''dbo.{t}'') AND i.[name] = ''IX_WPC_IO12''')",
            requiredActions: ["wouldModify"], deployedActions: ["modified"], requireTwins: true,
            indexOnly: true, xmlTier: xmlTier, exactDeploy: [$"index | [dbo].[{t}].[IX_WPC_IO12] | modified"]);
    }

    // The XML-ingest index-only procedure builds a table's XML compression change online, as the JSON one does.
    [Test]
    public void AnXmlCompressionChange_IsRebuiltOnline_ByTheXmlIndexOnlyQuench()
    {
        const string t = "WPC_IO12X";
        using var cmd = Open(xmlTier: true);
        cmd.CommandText = "SELECT COUNT(*) FROM sys.all_columns WHERE [object_id] = OBJECT_ID('sys.partitions') AND [name] = 'xml_compression'";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) Assert.Ignore("This server cannot report sys.partitions.xml_compression (SQL Server 2022 CU26+ / 2025).");
        static string Json(bool on) => Table(t, Cols("[A]", "[B]") + """, { "Name": "[Doc]", "DataType": "XML", "Nullable": true }""",
            $$""", "XmlCompression": {{(on ? "true" : "false")}}, "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ]""");
        DropTable(cmd, t);
        try
        {
            Quench(cmd, Json(false), whatIf: false, indexOnly: false, xmlTier: true);
            string Run(bool whatIf)
            {
                var printed = new System.Text.StringBuilder();
                var conn = (SqlConnection)cmd.Connection;
                SqlInfoMessageEventHandler handler = (_, e) => printed.AppendLine(e.Message);
                conn.InfoMessage += handler;
                try
                {
                    cmd.CommandText = $"EXEC SchemaSmith.IndexOnlyQuench @ProductName = '{Product}', @TableDefinitions = N'{ModelXmlSerializer.ToIngestXml(Json(true), "Tables", "Table").Replace("'", "''")}', " +
                                      $"@WhatIf = {(whatIf ? 1 : 0)}, @OnlineApply = 'PREFER'";
                    TransientRetry.Run(() => cmd.ExecuteNonQuery());
                }
                finally
                {
                    conn.InfoMessage -= handler;
                }
                return printed.ToString();
            }
            var preview = Run(whatIf: true);
            Run(whatIf: false);
            cmd.CommandText = $"EXEC('SELECT CAST(MAX(CAST(xml_compression AS INT)) AS VARCHAR(5)) FROM sys.partitions WHERE [object_id] = OBJECT_ID(''dbo.{t}'') AND index_id = 1')";
            var after = Convert.ToString(cmd.ExecuteScalar());
            Assert.Multiple(() =>
            {
                Assert.That(preview, Does.Contain("WITH (XML_COMPRESSION=ON, ONLINE = ON)"));
                Assert.That(after, Is.EqualTo("1"));
            });
        }
        finally
        {
            DropTable(cmd, t);
        }
    }

    // IO9
    [TestCase(false, TestName = "AFullTextIndexColumnChange_IsListedByTheIndexOnlyPreview")]
    [TestCase(true, TestName = "AFullTextIndexColumnChange_IsListedByTheXmlIndexOnlyPreview")]
    public void AFullTextIndexColumnChange_IsListedByTheIndexOnlyPreview(bool xmlTier)
    {
        const string t = "WPC_IO9";
        const string catalog = "WPC_IO9_FTCatalog";
        using (var probe = Open())
        {
            probe.CommandText = "SELECT CAST(FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') AS INT)";
            if (Convert.ToInt32(probe.ExecuteScalar()) != 1) Assert.Ignore("Full-text search is not installed on this SQL Server.");
        }
        static string Json(string columns) => Table(t, Cols("[A]") + """, { "Name": "[Title]", "DataType": "VARCHAR(200)", "Nullable": true }, { "Name": "[Body]", "DataType": "VARCHAR(200)", "Nullable": true }""",
            ", \"Indexes\": [ { \"Name\": \"[UDX_WPC_IO9]\", \"IndexColumns\": \"[Id]\", \"Unique\": true } ]" +
            $$""", "FullTextIndex": { "FullTextCatalog": "[{{catalog}}]", "KeyIndex": "[UDX_WPC_IO9]", "Columns": "{{columns}}", "ChangeTracking": "OFF" }""");
        Scenario([t], Json("[Title]"), Json("[Title],[Body]"), ["fullTextIndex"], [Row(t)],
            $"SELECT ISNULL((SELECT STRING_AGG(COL_NAME(ic.[object_id], ic.column_id), ',') WITHIN GROUP (ORDER BY COL_NAME(ic.[object_id], ic.column_id)) FROM sys.fulltext_index_columns ic WHERE ic.[object_id] = OBJECT_ID('dbo.{t}')), 'none')",
            setup: cmd => Exec(cmd, $"IF NOT EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE [name] = '{catalog}') CREATE FULLTEXT CATALOG [{catalog}]"),
            cleanup: cmd => Exec(cmd, $"IF EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE [name] = '{catalog}') DROP FULLTEXT CATALOG [{catalog}]"),
            requiredActions: ["wouldDrop", "wouldCreate"], deployedActions: ["dropped", "created"], requireTwins: true,
            indexOnly: true, xmlTier: xmlTier,
            exactDeploy: [$"fullTextIndex | [dbo].[{t}] | dropped", $"fullTextIndex | [dbo].[{t}] | created"]);
    }

    // G13: a build an earlier deploy left paused is resumed, and listed once.
    [TestCase(false, false, TestName = "APausedIndexBuildResume_IsListedOnceByThePreview")]
    [TestCase(true, false, TestName = "APausedIndexBuildResume_IsListedOnceByTheIndexOnlyPreview")]
    [TestCase(true, true, TestName = "APausedIndexBuildResume_IsListedOnceByTheXmlIndexOnlyPreview")]
    [NonParallelizable]
    public void APausedIndexBuildResume_IsListedOnceByThePreview(bool indexOnly, bool xmlTier)
    {
        const string t = "WPC_G13";
        const string index = "IX_WPC_G13";
        using (var probe = Open())
        {
            probe.CommandText = "SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion')) * 10 + CASE WHEN SERVERPROPERTY('EngineEdition') IN (3, 5, 8) THEN 1 ELSE 0 END";
            var v = Convert.ToInt32(probe.ExecuteScalar());
            if (v / 10 < 15 || v % 10 == 0) Assert.Ignore("A resumable online CREATE INDEX needs SQL Server 2019 (major 15) in an edition with online index operations.");
        }
        static string Json(string indexes) => Table(t, """, { "Name": "[W]", "DataType": "INT", "Nullable": true }""",
            $$""", "Indexes": [ { "Name": "[PK_{{t}}]", "PrimaryKey": true, "Clustered": true, "IndexColumns": "[Id]" }{{indexes}} ]""");
        Scenario([t], Json(""), Json($$""", { "Name": "[{{index}}]", "IndexColumns": "[W]" }"""), ["index"], [Row(t, index)],
            $"SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.{t}') AND [name] = '{index}') THEN 'built' " +
            $"WHEN EXISTS (SELECT 1 FROM sys.index_resumable_operations WHERE [object_id] = OBJECT_ID('dbo.{t}') AND [name] = '{index}' AND [state] = 1) THEN 'paused' ELSE 'none' END",
            afterBaseline: cmd =>
            {
                cmd.CommandTimeout = 600;
                Exec(cmd, $"""
                    WITH n AS (SELECT TOP (1000000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) r FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                    INSERT dbo.{t} (Id, W) SELECT r, CHECKSUM(NEWID()) FROM n
                    """);
                PauseABuild(t, index, xmlTier);
            },
            requiredActions: ["wouldCreate"], deployedActions: ["created"], requireTwins: true, indexOnly: indexOnly, xmlTier: xmlTier, alone: true,
            exactDeploy: [$"index | [dbo].[{t}].[{index}] | created"]);
    }

    // ANSI_PADDING is fixed when a column is created, so a declared change replaces the column in place.
    [TestCase(true, false, TestName = "AnAnsiPaddingOffChange_IsListedByThePreview")]
    [TestCase(false, true, TestName = "AnAnsiPaddingOnChange_IsListedByThePreview")]
    public void AnAnsiPaddingChange_IsListedByThePreview(bool before, bool after)
    {
        var t = before ? "WPC_G2PadOff" : "WPC_G2PadOn";
        string Json(bool padded) => Table(t, $$""", { "Name": "[Code]", "DataType": "VARCHAR(10)", "Nullable": true, "AnsiPadding": {{(padded ? "true" : "false")}} }""");
        Scenario([t], Json(before), Json(after), ["column"], [Row(t, "Code")],
            $"SELECT CAST(is_ansi_padded AS VARCHAR(5)) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{t}') AND [name] = 'Code'",
            afterBaseline: cmd => Exec(cmd, $"INSERT dbo.{t} (Id, Code) VALUES (1, 'ab')"),
            requiredActions: ["wouldModify"], deployedActions: ["modified"], requireTwins: true);
    }

    private void PauseABuild(string table, string index, bool xmlTier = false)
    {
        var database = xmlTier ? XmlTierDb() : _mainDb;
        var build = Task.Run(() =>
        {
            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(database);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 600;
            cmd.CommandText = $"CREATE INDEX [{index}] ON dbo.{table} ([W]) WITH (ONLINE = ON, RESUMABLE = ON, MAXDOP = 1)";
            try { cmd.ExecuteNonQuery(); } catch (SqlException) { }
        });
        using var probe = Open(xmlTier);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline && !build.IsCompleted)
        {
            if (Probe(probe, $"SELECT COUNT(*) FROM sys.index_resumable_operations WHERE [object_id] = OBJECT_ID('dbo.{table}') AND [name] = '{index}' AND [state] = 0") == "1")
            {
                Exec(probe, $"ALTER INDEX [{index}] ON dbo.{table} PAUSE");
                break;
            }
            Thread.Sleep(50);
        }
        build.Wait(TimeSpan.FromSeconds(120));
        Assert.That(Probe(probe, $"SELECT COUNT(*) FROM sys.index_resumable_operations WHERE [object_id] = OBJECT_ID('dbo.{table}') AND [name] = '{index}' AND [state] = 1"), Is.EqualTo("1"),
            $"{index} was not paused before it finished; grow the table if the build now outruns the poll");
    }

    // The deploys are what these tests cost, so the cases of one path (the full quench, the index-only one, and the index-only
    // one of the XML-ingest procedures) share a package and its three deploys. A step of a quench can run only because another
    // table in the package needs it, so a few cases stay alone: the ones no other change of their path should help along.
    private sealed record Case(string[] Tables, string Baseline, string Changed, string ProbeSql, Action<IDbCommand> Setup, Action<IDbCommand> AfterBaseline,
        Action<IDbCommand> Cleanup, bool IndexOnly, bool XmlTier, string StableSql, (string Sql, string Expected)[] DeployedReads);

    private sealed class Seen
    {
        public string Before, StableBefore, AfterPreview, StableAfterPreview, AfterDeploy, StableAfterDeploy;
        public List<AuditRow> Preview, Deployed;
        public List<(string Sql, string Expected, string Actual)> DeployedChecks;
    }

    private SharedPackages<Case, Seen> _packages;

    private SharedPackages<Case, Seen> Packages => _packages ??= new SharedPackages<Case, Seen>(this, c => c.Tables, c => (c.IndexOnly, c.XmlTier), Deploy,
        nameof(AnXmlCompressionChange_IsRebuiltOnline_ByTheXmlIndexOnlyQuench), nameof(EveryPackage_Deploys));

    [Test]
    public void EveryPackage_Deploys() =>
        Assert.That(Packages.All().Select(p => p.Failure), Has.All.Null, "each case of that package deployed alone instead");

    private List<Seen> Deploy(IReadOnlyList<Case> cases)
    {
        var (indexOnly, xmlTier) = (cases[0].IndexOnly, cases[0].XmlTier);
        var seen = cases.Select(_ => new Seen()).ToList();
        void Each(Action<Case, Seen> read)
        {
            for (var i = 0; i < cases.Count; i++) read(cases[i], seen[i]);
        }
        static string StableOf(IDbCommand command, Case c) => c.StableSql == null ? null : Probe(command, c.StableSql);
        var baseline = Package(cases.Select(c => c.Baseline));
        var changed = Package(cases.Select(c => c.Changed));

        using var cmd = Open(xmlTier);
        void DropTables() { foreach (var t in cases.SelectMany(c => c.Tables)) DropTable(cmd, t); }
        DropTables();
        try
        {
            Each((c, _) => c.Setup?.Invoke(cmd));
            if (xmlTier) Quench(cmd, baseline, whatIf: false, indexOnly: false, xmlTier: true);
            else RunTableQuenchProc(cmd, baseline, productName: Product);
            Each((c, _) => c.AfterBaseline?.Invoke(cmd));
            Each((c, s) => (s.Before, s.StableBefore) = (Probe(cmd, c.ProbeSql), StableOf(cmd, c)));

            ClearAudit(cmd);
            Quench(cmd, changed, whatIf: true, indexOnly, xmlTier);
            var preview = ReadAudit(cmd);
            Each((c, s) => (s.Preview, s.AfterPreview, s.StableAfterPreview) = (Naming(preview, c.Tables), Probe(cmd, c.ProbeSql), StableOf(cmd, c)));

            ClearAudit(cmd);
            Quench(cmd, changed, whatIf: false, indexOnly, xmlTier);
            var deployed = ReadAudit(cmd);
            Each((c, s) => (s.Deployed, s.AfterDeploy, s.StableAfterDeploy) = (Naming(deployed, c.Tables), Probe(cmd, c.ProbeSql), StableOf(cmd, c)));
            Each((c, s) => s.DeployedChecks = (c.DeployedReads ?? []).Select(r => (r.Sql, r.Expected, Actual: Probe(cmd, r.Sql))).ToList());
            return seen;
        }
        finally
        {
            DropTables();
            Each((c, _) => c.Cleanup?.Invoke(cmd));
        }
    }

    // xmlTier runs every quench in a database kindled with the XML-ingest procedures, which take the package as XML.
    // rowNames are the whole names of the rows that list the change. exactDeploy lists every counted row ("type | name |
    // action") the real deploy must record for these tables, and no other; with the twin check that makes the preview exact
    // too. stableSql must read the same before, after the preview and after the deploy; deployedReads pairs a query with the
    // value it must read once the deploy has run. alone deploys the case in a package of its own.
    private void Scenario(string[] tables, string baseline, string changed, string[] types, string[] rowNames, string probeSql,
        string[] requiredActions = null, Action<IDbCommand> setup = null, Action<IDbCommand> afterBaseline = null,
        Action<IDbCommand> cleanup = null, string[] deployedActions = null,
        string detailFragment = null, bool requireTwins = false, bool indexOnly = false, bool xmlTier = false,
        string[] exactDeploy = null, string stableSql = null, (string Sql, string Expected)[] deployedReads = null, bool alone = false)
    {
        var declared = new Case(tables, baseline, changed, probeSql, setup, afterBaseline, cleanup, indexOnly, xmlTier, stableSql, deployedReads);
        if (Packages.Declares(declared, alone)) return;
        var seen = alone ? Deploy([declared])[0] : Packages.SeenBy(declared);
        var (preview, deployed) = (seen.Preview, seen.Deployed);

        var expectedNames = string.Join(" or ", rowNames);
        var report = $"{Environment.NewLine}  preview rows: {Describe(preview)}{Environment.NewLine}  deploy rows: {Describe(deployed)}" +
                     $"{Environment.NewLine}  catalog before / after preview / after deploy: {seen.Before} / {seen.AfterPreview} / {seen.AfterDeploy}" +
                     (stableSql == null ? "" : $"{Environment.NewLine}  stable before / after preview / after deploy: {seen.StableBefore} / {seen.StableAfterPreview} / {seen.StableAfterDeploy}");
        TestContext.Out.WriteLine(report);
        bool Names(AuditRow r) => types.Contains(r.Type) && rowNames.Contains(r.Name);

        Assert.Multiple(() =>
        {
            Assert.That(seen.AfterDeploy, Is.Not.EqualTo(seen.Before), "the real deploy must change the database, or this test proves nothing." + report);
            Assert.That(seen.AfterPreview, Is.EqualTo(seen.Before), "the preview must not apply the change." + report);
            if (requiredActions == null)
                Assert.That(preview.Any(r => Names(r) && CountedActions.Contains(r.Action)),
                    $"expected a counted {string.Join("/", types)} row naming {expectedNames}." + report);
            else
                foreach (var action in requiredActions)
                    Assert.That(preview.Any(r => Names(r) && r.Action == action),
                        $"expected a {string.Join("/", types)} {action} row naming {expectedNames}." + report);
            // The real run's summary lists the change too, from the same statement the preview read.
            foreach (var action in deployedActions ?? [])
                Assert.That(deployed.Any(r => Names(r) && r.Action == action),
                    $"expected the deploy to record a {string.Join("/", types)} {action} row naming {expectedNames}." + report);
            if (detailFragment != null)
                foreach (var r in preview.Concat(deployed).Where(r => Names(r) && r.Action is "wouldRename" or "renamed"))
                    Assert.That(r.Detail ?? "", Does.Contain(detailFragment), $"the {r.Action} row for {r.Name} must name the old name {detailFragment} in Detail." + report);
            // Every change the deploy records for these tables is one the preview listed, once, and nothing more.
            if (requireTwins)
                Assert.That(Twins(preview, tables, r => CountedActions.Contains(r.Action), PreviewToApplied),
                    Is.EquivalentTo(Twins(deployed, tables, r => AppliedActions.Contains(r.Action), a => a)),
                    "the preview and the real deploy must list the same changes for these tables." + report);
            if (exactDeploy != null)
                Assert.That(Twins(deployed, tables, r => AppliedActions.Contains(r.Action), a => a), Is.EquivalentTo(exactDeploy),
                    "the real deploy must record exactly these rows for these tables." + report);
            if (stableSql != null)
                Assert.That((seen.StableAfterPreview, seen.StableAfterDeploy), Is.EqualTo((seen.StableBefore, seen.StableBefore)),
                    "an object neither run should touch was changed." + report);
            foreach (var (sql, expected, actual) in seen.DeployedChecks)
                Assert.That(actual, Is.EqualTo(expected), $"after the deploy, {sql}" + report);
        });
    }

    private void Quench(IDbCommand cmd, string json, bool whatIf, bool indexOnly, bool xmlTier = false)
    {
        if (!indexOnly && !xmlTier)
        {
            RunTableQuenchProc(cmd, json, whatIf: whatIf, productName: Product);
            return;
        }
        var definitions = xmlTier ? ModelXmlSerializer.ToIngestXml(json, "Tables", "Table") : json;
        cmd.CommandTimeout = 600;
        cmd.CommandText = $"EXEC SchemaSmith.{(indexOnly ? "IndexOnlyQuench" : "TableQuench")} @ProductName = '{Product}', " +
                          $"@TableDefinitions = N'{definitions.Replace("'", "''")}', @WhatIf = {(whatIf ? 1 : 0)}";
        TransientRetry.Run(() => cmd.ExecuteNonQuery());
    }

    // The XML-ingest procedures are a separate set, so they get their own database, kindled on first use.
    private string _xmlTierDb;

    private string XmlTierDb()
    {
        if (_xmlTierDb != null) return _xmlTierDb;
        var name = $"wpc_xmltier_{Guid.NewGuid().ToString("N")[..8]}";
        using (var master = Open(null))
            Exec(master, $"CREATE DATABASE [{name}]");
        _xmlTierDb = name;
        using var cmd = Open(true);
        cmd.CommandTimeout = 0;
        ForgeKindler.KindleTheForge(cmd, Platform.SqlServer, forceReKindle: true, IngestEncoding.Xml);
        return _xmlTierDb;
    }

    [OneTimeTearDown]
    public void DropXmlTierDatabase()
    {
        if (_xmlTierDb == null) return;
        using var master = Open(null);
        Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(master, _xmlTierDb);
        _xmlTierDb = null;
    }

    private static readonly string[] AppliedActions = ["created", "modified", "renamed", "rebuilt", "changed", "dropped"];

    private static string PreviewToApplied(string action) => action switch
    {
        "wouldCreate" => "created", "wouldModify" => "modified", "wouldRename" => "renamed",
        "wouldRebuild" => "rebuilt", "wouldChange" => "changed", "wouldDrop" => "dropped", _ => action
    };

    private static List<string> Twins(List<AuditRow> rows, string[] tables, Func<AuditRow, bool> counts, Func<string, string> action) =>
        rows.Where(r => counts(r) && tables.Any(t => r.Name.Contains(t)))
            .Select(r => $"{r.Type} | {r.Name} | {action(r.Action)}").ToList();

    private static string Cols(params string[] names) =>
        string.Concat(names.Select(n => $$""", { "Name": "{{n}}", "DataType": "INT", "Nullable": true }"""));

    private static string Computed(string name, string expression, bool persisted) =>
        $$""", { "Name": "{{name}}", "DataType": "INT", "ComputedExpression": "{{expression}}", "Persisted": {{(persisted ? "true" : "false")}} }""";

    // Every table gets an Id column first; extra columns arrive with their leading comma.
    private static string Table(string name, string extraColumns, string extraProperties = "") => $$"""
        [{ "Schema": "[dbo]", "Name": "[{{name}}]", "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }{{extraColumns}} ]{{extraProperties}} }]
        """;

    private static string Row(string table, string item = null) => $"[dbo].[{table}]" + (item == null ? "" : $".[{item}]");

    private static string Package(IEnumerable<string> tableArrays) => $"[{string.Join(",", tableArrays.Select(Strip))}]";

    // SharedPackages refuses a table name that is part of another case's, so a row naming a table is that case's.
    private static List<AuditRow> Naming(List<AuditRow> rows, string[] tables) => rows.Where(r => tables.Any(r.Name.Contains)).ToList();

    private static string Strip(string tableArray) => tableArray.Trim().TrimStart('[').TrimEnd(']');

    private static string StatColumnsProbe(string table, string stat) =>
        $"SELECT ISNULL((SELECT STRING_AGG(COL_NAME(sc.[object_id], sc.column_id), ',') WITHIN GROUP (ORDER BY sc.stats_column_id) FROM sys.stats s JOIN sys.stats_columns sc ON sc.[object_id] = s.[object_id] AND sc.stats_id = s.stats_id WHERE s.[object_id] = OBJECT_ID('dbo.{table}') AND s.[name] = '{stat}'), 'none')";

    // An XML index is an index of the same name on the primary's internal table; a re-create gives it a new partition,
    // a rename keeps it, so the same partition_id means the index was left alone.
    private static string XmlIndexIdentityProbe(string table, string index) =>
        $"SELECT ISNULL((SELECT CAST(p.partition_id AS VARCHAR(20)) FROM sys.internal_tables it JOIN sys.indexes xsi ON xsi.[object_id] = it.[object_id] AND xsi.[name] = '{index}' JOIN sys.partitions p ON p.[object_id] = xsi.[object_id] AND p.index_id = xsi.index_id WHERE it.parent_object_id = OBJECT_ID('dbo.{table}')), 'none')";

    private static string IndexNamesProbe(string table) =>
        $"SELECT ISNULL((SELECT STRING_AGG([name], ',') WITHIN GROUP (ORDER BY [name]) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.{table}') AND index_id > 0), 'none')";

    // false: the main database; true: the XML-tier database; null: master.
    private IDbCommand Open(bool? xmlTier = false)
    {
        var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        if (xmlTier != null) conn.ChangeDatabase(xmlTier.Value ? XmlTierDb() : _mainDb);
        var cmd = new DisposingCommand(conn);
        cmd.CommandTimeout = 300;
        return cmd;
    }

    // Closes the connection with the command, so a helper can hand out one disposable.
    private sealed class DisposingCommand(IDbConnection conn) : IDbCommand
    {
        private readonly IDbCommand _inner = conn.CreateCommand();
        public void Dispose() { _inner.Dispose(); conn.Dispose(); }
        public void Cancel() => _inner.Cancel();
        public IDbDataParameter CreateParameter() => _inner.CreateParameter();
        public int ExecuteNonQuery() => _inner.ExecuteNonQuery();
        public IDataReader ExecuteReader() => _inner.ExecuteReader();
        public IDataReader ExecuteReader(CommandBehavior behavior) => _inner.ExecuteReader(behavior);
        public object ExecuteScalar() => _inner.ExecuteScalar();
        public void Prepare() => _inner.Prepare();
        public string CommandText { get => _inner.CommandText; set => _inner.CommandText = value; }
        public int CommandTimeout { get => _inner.CommandTimeout; set => _inner.CommandTimeout = value; }
        public CommandType CommandType { get => _inner.CommandType; set => _inner.CommandType = value; }
        public IDbConnection Connection { get => _inner.Connection; set => _inner.Connection = value; }
        public IDataParameterCollection Parameters => _inner.Parameters;
        public IDbTransaction Transaction { get => _inner.Transaction; set => _inner.Transaction = value; }
        public UpdateRowSource UpdatedRowSource { get => _inner.UpdatedRowSource; set => _inner.UpdatedRowSource = value; }
    }

    private static void Exec(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string Probe(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        var value = cmd.ExecuteScalar();
        return value == null || value is DBNull ? "<null>" : value.ToString();
    }

    // A system-versioned table's history goes with it; a dropped ledger table is renamed aside by the engine; a paused
    // index build is abandoned first.
    private static void DropTable(IDbCommand cmd, string table) => Exec(cmd, $"""
        DECLARE @p NVARCHAR(128)
        IF OBJECT_ID('sys.index_resumable_operations') IS NOT NULL
          EXEC sp_executesql N'SELECT TOP 1 @p = [name] FROM sys.index_resumable_operations WHERE [object_id] = OBJECT_ID(''dbo.{table}'')', N'@p NVARCHAR(128) OUTPUT', @p OUTPUT
        DECLARE @abort NVARCHAR(400) = N'ALTER INDEX ' + QUOTENAME(@p) + N' ON dbo.{table} ABORT'
        IF @p IS NOT NULL EXEC(@abort)
        DECLARE @h NVARCHAR(600) = (SELECT QUOTENAME(OBJECT_SCHEMA_NAME(history_table_id)) + '.' + QUOTENAME(OBJECT_NAME(history_table_id))
                                      FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.{table}') AND temporal_type = 2)
        IF @h IS NOT NULL BEGIN ALTER TABLE dbo.{table} SET (SYSTEM_VERSIONING = OFF); EXEC('DROP TABLE ' + @h) END
        DROP TABLE IF EXISTS dbo.{table}
        """);

    private static void ClearAudit(IDbCommand cmd) => Exec(cmd, "DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID");

    private static List<AuditRow> ReadAudit(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT ObjectType, ObjectName, ActionType, Detail FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID ORDER BY Id";
        using var reader = cmd.ExecuteReader();
        var rows = new List<AuditRow>();
        while (reader.Read())
            rows.Add(new AuditRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    private static string Describe(List<AuditRow> rows) =>
        rows.Count == 0 ? "(none)" : string.Join("; ", rows.Select(r => $"{r.Type}/{r.Action}/{r.Name}{(r.Detail == null ? "" : $" ({r.Detail})")}"));

    private sealed record AuditRow(string Type, string Name, string Action, string Detail);
}
