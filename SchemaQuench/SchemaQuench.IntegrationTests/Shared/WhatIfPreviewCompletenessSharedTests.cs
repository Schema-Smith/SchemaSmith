// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

// --WhatIf and --Drift count the 'would' rows the table procedures write to SchemaSmith_ChangeAudit. Each test here
// deploys a baseline, previews a change the real deploy applies, and asserts the preview listed it with exactly the
// actions the real deploy then records. A control preview of the unchanged baseline must count nothing for the table
// first, so the row cannot come from unrelated churn. Each test then checks the catalog moved, so a green result cannot
// come from a change that was never a change.
public abstract class WhatIfPreviewCompletenessSharedTests : BaseTableQuenchTests
{
    private const string Product = "WhatIfPreviewCompleteness Tests";

    private static readonly HashSet<string> CountedActions =
        new(StringComparer.Ordinal) { "wouldCreate", "wouldModify", "wouldRename", "wouldRebuild", "wouldChange", "wouldDrop" };

    private static readonly HashSet<string> AppliedActions =
        new(StringComparer.Ordinal) { "created", "modified", "renamed", "rebuilt", "changed", "dropped" };

    private static readonly string[] ModifyPreview = ["wouldModify"];
    private static readonly string[] ModifyDeployed = ["modified"];
    private static readonly string[] DropAndCreatePreview = ["wouldDrop", "wouldCreate"];
    private static readonly string[] DropAndCreateDeployed = ["dropped", "created"];

    // ---------------------------------------------------------------- M1: table options

    // M1
    [Test]
    public void ATableEngineChange_IsListedByThePreview()
    {
        const string t = "wpc_m1_engine";
        Scenario([t], TableJson(t, options: """, "Engine": "InnoDB" """), TableJson(t, options: """, "Engine": "MyISAM" """),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(NormalizedCreate(cmd, t), Does.Contain("ENGINE=MYISAM"), "the real deploy must have moved the table to MyISAM"),
            details: ["ENGINE"]);
    }

    // M1
    [Test]
    public void ATableDefaultCollationChange_IsListedByThePreview()
    {
        const string t = "wpc_m1_collation";
        Scenario([t], TableJson(t, options: """, "Collation": "utf8mb4_unicode_ci" """), TableJson(t, options: """, "Collation": "utf8mb4_bin" """),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(Scalar(cmd, $"SELECT TABLE_COLLATION FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}'"),
                Is.EqualTo("utf8mb4_bin"), "the real deploy must have changed the table's default collation"),
            details: ["COLLATE"]);
    }

    // M1
    [Test]
    public void ATableDefaultCharacterSetChange_IsListedByThePreview()
    {
        const string t = "wpc_m1_charset";
        Scenario([t], TableJson(t, options: """, "CharacterSet": "utf8mb4" """), TableJson(t, options: """, "CharacterSet": "latin1" """),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(Scalar(cmd, $"SELECT TABLE_COLLATION FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}'"),
                Does.StartWith("latin1_"), "the real deploy must have changed the table's default character set"),
            details: ["CHARACTER SET"]);
    }

    // M1
    [Test]
    public void ATableCommentChange_IsListedByThePreview()
    {
        const string t = "wpc_m1_comment";
        Scenario([t], TableJson(t, options: """, "Description": "before" """), TableJson(t, options: """, "Description": "after" """),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(Scalar(cmd, $"SELECT TABLE_COMMENT FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}'"),
                Is.EqualTo("after"), "the real deploy must have changed the table comment"),
            details: ["COMMENT"]);
    }

    // M1
    [Test]
    public void ATableRowFormatChange_IsListedByThePreview()
    {
        const string t = "wpc_m1_rowformat";
        Scenario([t], TableJson(t, options: """, "RowFormat": "Dynamic" """), TableJson(t, options: """, "RowFormat": "Compact" """),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(NormalizedCreate(cmd, t), Does.Contain("ROW_FORMAT=COMPACT"), "the real deploy must have changed the row format"),
            details: ["ROW_FORMAT"]);
    }

    // M1: two options changed at once are two changes, each listed under its own option.
    [Test]
    public void TwoTableOptionChanges_AreListedAsOneRowEach()
    {
        const string t = "wpc_m1_two";
        Scenario([t], TableJson(t, options: """, "Description": "before", "RowFormat": "Dynamic" """),
            TableJson(t, options: """, "Description": "after", "RowFormat": "Compact" """),
            "table", [t], ["wouldModify", "wouldModify"], ["modified", "modified"],
            cmd => Assert.That(NormalizedCreate(cmd, t), Does.Contain("ROW_FORMAT=COMPACT").And.Contain("COMMENT='AFTER'"),
                "the real deploy must have changed both the row format and the comment"),
            details: ["COMMENT", "ROW_FORMAT"]);
    }

    // M1
    [Test]
    public void ARaisedAutoIncrementSeed_IsListedByThePreview()
    {
        const string t = "wpc_m1_autoinc";
        const string id = """, "AutoIncrement": true""";
        Scenario([t], TableJson(t, idExtra: id), TableJson(t, idExtra: id, options: """, "AutoIncrementValue": 5000 """),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(NormalizedCreate(cmd, t), Does.Contain("AUTO_INCREMENT=5000"), "the real deploy must have raised the seed"),
            details: ["AUTO_INCREMENT"]);
    }

    // M1
    [Test]
    public void ATableKeyBlockSizeChange_IsListedByThePreview()
    {
        const string t = "wpc_m1_keyblock";
        Scenario([t], TableJson(t, options: """, "RowFormat": "Compressed", "KeyBlockSize": 8 """),
            TableJson(t, options: """, "RowFormat": "Compressed", "KeyBlockSize": 4 """),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(NormalizedCreate(cmd, t), Does.Contain("KEY_BLOCK_SIZE=4"), "the real deploy must have changed KEY_BLOCK_SIZE"),
            details: ["KEY_BLOCK_SIZE"]);
    }

    // M1
    [Test]
    public void ATableCompressionChange_IsListedByThePreview()
    {
        if (Platform != Platform.MySQL)
            Assert.Ignore("COMPRESSION is MySQL's table option; MariaDB spells it PAGE_COMPRESSED (see the PageCompressed test).");
        const string t = "wpc_m1_compression";
        Scenario([t], TableJson(t), TableJson(t, options: """, "Compression": "zlib" """),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(NormalizedCreate(cmd, t), Does.Contain("COMPRESSION='ZLIB'"), "the real deploy must have set COMPRESSION"),
            details: ["COMPRESSION"]);
    }

    // M1
    [Test]
    public void TurningOnPageCompression_IsListedByThePreview()
    {
        if (Platform != Platform.MariaDb)
            Assert.Ignore("PAGE_COMPRESSED is MariaDB's table option; MySQL spells it COMPRESSION (see the Compression test).");
        const string t = "wpc_m1_pagecomp";
        Scenario([t], TableJson(t), TableJson(t, options: """, "PageCompressed": true """),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(NormalizedCreate(cmd, t), Does.Match("PAGE_COMPRESSED='?(1|ON)'?"), "the real deploy must have turned on page compression"),
            details: ["PAGE_COMPRESSED"]);
    }

    // ---------------------------------------------------------------- M2: system versioning on an existing table

    // M2
    [Test]
    public void AddingSystemVersioningToAnExistingTable_IsListedByThePreview()
    {
        if (Platform != Platform.MariaDb)
            Assert.Ignore("System versioning is MariaDB only.");
        if (MySqlServerVersion() < 1003)
            Assert.Ignore("System versioning needs MariaDB 10.3.");
        const string t = "wpc_m2_sysver";
        Scenario([t], TableJson(t), TableJson(t, options: """, "IsSystemVersioned": true """),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(Scalar(cmd, $"SELECT TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}'"),
                Is.EqualTo("SYSTEM VERSIONED"), "the real deploy must have added system versioning"),
            details: ["SYSTEM VERSIONING"]);
    }

    // M2: excluding a column from an already versioned table changes that column in place, once, in both modes.
    [Test]
    public void ExcludingAColumnFromSystemVersioning_IsListedOnceInBothModes()
    {
        if (Platform != Platform.MariaDb)
            Assert.Ignore("System versioning is MariaDB only.");
        if (MySqlServerVersion() < 1003)
            Assert.Ignore("System versioning needs MariaDB 10.3.");
        const string t = "wpc_m2_exclude";
        const string versioned = """, "IsSystemVersioned": true """;
        static string Payload(bool excluded) => $$""", { "Name": "`payload`", "DataType": "INT", "Nullable": true, "WithoutSystemVersioning": {{(excluded ? "true" : "false")}} }""";
        Scenario([t], TableJson(t, options: versioned, columns: Payload(false)), TableJson(t, options: versioned, columns: Payload(true)),
            "column", [$"{t}.payload"], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(Scalar(cmd, $"SELECT EXTRA FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}' AND COLUMN_NAME = 'payload'"),
                Does.Contain("WITHOUT SYSTEM VERSIONING").IgnoreCase, "the real deploy must have excluded payload from versioning"),
            // MariaDB refuses to alter a column of a versioned table without the history opt-in (4119).
            keepsHistory: true);
    }

    // M2: versioning a table and excluding one of its columns in the same deploy: the preview lists what the deploy records.
    [Test]
    public void VersioningATableWithAnExcludedColumn_IsListedTheSameInBothModes()
    {
        if (Platform != Platform.MariaDb)
            Assert.Ignore("System versioning is MariaDB only.");
        if (MySqlServerVersion() < 1003)
            Assert.Ignore("System versioning needs MariaDB 10.3.");
        const string t = "wpc_m2_versionexclude";
        static string Json(bool versioned) => TableJson(t, options: versioned ? """, "IsSystemVersioned": true """ : "",
            columns: $$""", { "Name": "`payload`", "DataType": "INT", "Nullable": true, "WithoutSystemVersioning": {{(versioned ? "true" : "false")}} }""");
        Scenario([t], Json(false), Json(true),
            "column", [$"{t}.payload"], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(Scalar(cmd, $"SELECT EXTRA FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}' AND COLUMN_NAME = 'payload'"),
                Does.Contain("WITHOUT SYSTEM VERSIONING").IgnoreCase, "the real deploy must have versioned the table with payload excluded"),
            details: ["WITHOUT SYSTEM VERSIONING"],
            // The exclusion is column DDL on a now-versioned table, which MariaDB allows only with the history opt-in.
            keepsHistory: true);
    }

    // M2: a column added excluded to a table versioned in the same deploy is one create; its clause is part of creating it.
    [Test]
    public void AnExcludedColumnAddedWhileVersioningATable_IsListedAsOneCreate()
    {
        if (Platform != Platform.MariaDb)
            Assert.Ignore("System versioning is MariaDB only.");
        if (MySqlServerVersion() < 1003)
            Assert.Ignore("System versioning needs MariaDB 10.3.");
        const string t = "wpc_m2_addexclude";
        const string payload = """, { "Name": "`payload`", "DataType": "INT", "Nullable": true, "WithoutSystemVersioning": true }""";
        Scenario([t], TableJson(t), TableJson(t, options: """, "IsSystemVersioned": true """, columns: payload),
            "column", [$"{t}.payload"], ["wouldCreate"], ["created"],
            cmd => Assert.That(Scalar(cmd, $"SELECT EXTRA FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}' AND COLUMN_NAME = 'payload'"),
                Does.Contain("WITHOUT SYSTEM VERSIONING").IgnoreCase, "the real deploy must have added payload excluded from versioning"),
            keepsHistory: true);
    }

    // ---------------------------------------------------------------- M3: generated status changes

    private const string PlainCalc = """, { "Name": "`Calc`", "DataType": "INT", "Nullable": true }""";
    private const string VirtualCalc = """, { "Name": "`Calc`", "DataType": "INT", "GenerationExpression": "`Id` * 2", "Generated": "VIRTUAL" }""";
    private const string StoredCalc = """, { "Name": "`Calc`", "DataType": "INT", "GenerationExpression": "`Id` * 2", "Generated": "STORED" }""";

    // M3: the engine cannot change a column's generated status in place, so the deploy drops the column and adds it back.
    [Test]
    public void APlainColumnBecomingGenerated_IsListedByThePreview()
    {
        const string t = "wpc_m3_to_gen";
        Scenario([t], TableJson(t, columns: PlainCalc), TableJson(t, columns: VirtualCalc),
            "column", [$"{t}.Calc"], DropAndCreatePreview, DropAndCreateDeployed,
            cmd => Assert.That(GetGenerationExpression(cmd, t, "Calc"), Is.Not.Null.And.Not.Empty,
                "the real deploy must have made Calc a generated column"));
    }

    // M3
    [Test]
    public void AGeneratedColumnBecomingPlain_IsListedByThePreview()
    {
        const string t = "wpc_m3_to_plain";
        Scenario([t], TableJson(t, columns: VirtualCalc), TableJson(t, columns: PlainCalc),
            "column", [$"{t}.Calc"], DropAndCreatePreview, DropAndCreateDeployed,
            cmd => Assert.That(GetGenerationExpression(cmd, t, "Calc") ?? "", Is.Empty,
                "the real deploy must have made Calc a plain column"));
    }

    // M3
    [Test]
    public void AGeneratedColumnSwitchingFromVirtualToStored_IsListedByThePreview()
    {
        const string t = "wpc_m3_kind";
        Scenario([t], TableJson(t, columns: VirtualCalc), TableJson(t, columns: StoredCalc),
            "column", [$"{t}.Calc"], DropAndCreatePreview, DropAndCreateDeployed,
            cmd =>
            {
                var extra = Scalar(cmd, $"SELECT EXTRA FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}' AND COLUMN_NAME = 'Calc'").ToUpperInvariant();
                Assert.That(extra.Contains("STORED") || extra.Contains("PERSISTENT"), Is.True,
                    $"the real deploy must have made Calc a stored column; EXTRA reads '{extra}'");
            });
    }

    // ---------------------------------------------------------------- M4: modified foreign keys

    private static string FkJson(string prefix, string relatedColumn, string deleteAction) => $$"""
        [
        { "Name": "`{{prefix}}_parent`",
          "Columns": [ { "Name": "`Id`", "DataType": "INT", "Nullable": false },
                       { "Name": "`Code`", "DataType": "INT", "Nullable": false } ],
          "Indexes": [ { "Name": "`PK_{{prefix}}_parent`", "PrimaryKey": true, "IndexColumns": "`Id`" },
                       { "Name": "`UQ_{{prefix}}_parent_Code`", "Unique": true, "IndexColumns": "`Code`" } ] },
        { "Name": "`{{prefix}}_child`",
          "Columns": [ { "Name": "`Id`", "DataType": "INT", "Nullable": false },
                       { "Name": "`ParentRef`", "DataType": "INT", "Nullable": false } ],
          "Indexes": [ { "Name": "`PK_{{prefix}}_child`", "PrimaryKey": true, "IndexColumns": "`Id`" } ],
          "ForeignKeys": [ { "Name": "`FK_{{prefix}}`", "Columns": "`ParentRef`", "RelatedTable": "`{{prefix}}_parent`",
                             "RelatedColumns": "`{{relatedColumn}}`", "DeleteAction": "{{deleteAction}}" } ] }
        ]
        """;

    // M4
    [Test]
    public void AForeignKeyPointedAtDifferentColumns_IsListedByThePreview()
    {
        const string p = "wpc_m4_cols";
        Scenario([$"{p}_child", $"{p}_parent"], FkJson(p, "Id", "NO ACTION"), FkJson(p, "Code", "NO ACTION"),
            "foreignKey", [$"{p}_child.FK_{p}"], DropAndCreatePreview, DropAndCreateDeployed,
            cmd => Assert.That(Scalar(cmd, "SELECT REFERENCED_COLUMN_NAME FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE"
                                          + $" WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{p}_child' AND CONSTRAINT_NAME = 'FK_{p}'"),
                // MySQL 8.0.0 to 8.0.13 store the referenced column's name in lower case.
                Is.EqualTo("Code").IgnoreCase, "the real deploy must have re-pointed the key at Code"));
    }

    // M4
    [Test]
    public void AForeignKeyDeleteActionChange_IsListedByThePreview()
    {
        const string p = "wpc_m4_del";
        Scenario([$"{p}_child", $"{p}_parent"], FkJson(p, "Id", "NO ACTION"), FkJson(p, "Id", "CASCADE"),
            "foreignKey", [$"{p}_child.FK_{p}"], DropAndCreatePreview, DropAndCreateDeployed,
            cmd => Assert.That(Scalar(cmd, "SELECT DELETE_RULE FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS"
                                          + $" WHERE CONSTRAINT_SCHEMA = DATABASE() AND TABLE_NAME = '{p}_child' AND CONSTRAINT_NAME = 'FK_{p}'"),
                Is.EqualTo("CASCADE"), "the real deploy must have changed the key's ON DELETE rule"),
            // No column changes here, and in a package other tables' columns would.
            alone: true);
    }

    // M4b: tables spelled in mixed case, which a lower_case_table_names=1 server stores in lowercase; the key is still
    // listed once to drop and once to create, whichever pass lists it.
    [Test]
    public void AForeignKeyOnMixedCaseTables_IsListedOnceByThePreview()
    {
        const string p = "Wpc_M4_Case";
        Scenario([$"{p}_child", $"{p}_parent"], FkJson(p, "Id", "NO ACTION"), FkJson(p, "Code", "CASCADE"),
            "foreignKey", [$"{p}_child.FK_{p}"], DropAndCreatePreview, DropAndCreateDeployed,
            cmd => Assert.That(Scalar(cmd, "SELECT DELETE_RULE FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS"
                                          + $" WHERE CONSTRAINT_SCHEMA = DATABASE() AND LOWER(TABLE_NAME) = LOWER('{p}_child') AND LOWER(CONSTRAINT_NAME) = LOWER('FK_{p}')"),
                Is.EqualTo("CASCADE"), "the real deploy must have changed the key"));
    }

    // ---------------------------------------------------------------- M5: index renames

    private const string LabelColumn = """, { "Name": "`Label`", "DataType": "VARCHAR(50)", "Nullable": true }""";

    private static string LabelIndex(string name) => $$""", { "Name": "`{{name}}`", "IndexColumns": "`Label`", "Unique": false, "PrimaryKey": false }""";

    // M5: a rename is metadata only, so it is one rename under the new name (the old in Detail), never a drop and a create.
    [Test]
    public void AnIndexRename_IsListedByThePreview_AsOneChangeNotADropAndCreate()
    {
        const string t = "wpc_m5_rename";
        const string before = "IX_wpc_m5_before";
        const string after = "IX_wpc_m5_after";
        Scenario([t], TableJson(t, columns: LabelColumn, indexes: LabelIndex(before)), TableJson(t, columns: LabelColumn, indexes: LabelIndex(after)),
            "index", [$"{t}.{before}", $"{t}.{after}"], ["wouldRename"], ["renamed"],
            cmd => Assert.Multiple(() =>
            {
                Assert.That(IndexExists(cmd, t, after), Is.True, "the real deploy must have the index under its new name");
                Assert.That(IndexExists(cmd, t, before), Is.False, "and no longer under its old one");
            }),
            renamedFrom: before, renamedTo: after);
    }

    // M5: MySQL renames an index respelled only in case. MariaDB drops and re-creates it instead (a case-only RENAME INDEX
    // corrupts InnoDB's dictionary on the versions MDEV-34951 affects), so there the deploy records a drop and a create.
    [Test]
    public void AnIndexRespelledOnlyInCase_IsListedByThePreview()
    {
        const string t = "wpc_m5_case";
        const string before = "IX_Wpc_M5_Case";
        const string after = "ix_wpc_m5_CASE";
        var mariaDb = Platform == Platform.MariaDb;
        Scenario([t], TableJson(t, columns: LabelColumn, indexes: LabelIndex(before)), TableJson(t, columns: LabelColumn, indexes: LabelIndex(after)),
            "index", [$"{t}.{after}"], mariaDb ? DropAndCreatePreview : ["wouldRename"], mariaDb ? DropAndCreateDeployed : ["renamed"],
            cmd => Assert.That(Scalar(cmd, "SELECT DISTINCT INDEX_NAME FROM INFORMATION_SCHEMA.STATISTICS"
                                          + $" WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}' AND LOWER(INDEX_NAME) = LOWER('{after}')"),
                Is.EqualTo(after), "the real deploy must have respelled the index"),
            renamedFrom: mariaDb ? null : before, renamedTo: mariaDb ? null : after);
    }

    // ---------------------------------------------------------------- IO: the index-only path

    // IO1: the index-only path records a rename as the full quench does. These engines have no index fill factor.
    [Test]
    public void AnIndexRename_IsListedByTheIndexOnlyPreview()
    {
        const string t = "wpc_io1_rename";
        const string before = "IX_wpc_io1_before";
        const string after = "IX_wpc_io1_after";
        Scenario([t], TableJson(t, columns: LabelColumn, indexes: LabelIndex(before)), TableJson(t, columns: LabelColumn, indexes: LabelIndex(after)),
            "index", [$"{t}.{before}", $"{t}.{after}"], ["wouldRename"], ["renamed"],
            cmd => Assert.Multiple(() =>
            {
                Assert.That(IndexExists(cmd, t, after), Is.True, "the real deploy must have the index under its new name");
                Assert.That(IndexExists(cmd, t, before), Is.False, "and no longer under its old one");
            }),
            renamedFrom: before, renamedTo: after, indexOnly: true, exactDeploy: [$"index | {t}.{after.ToLowerInvariant()} | renamed"]);
    }

    // IO2: MySQL renames an index respelled only in case; MariaDB drops and re-creates it (see M5).
    [Test]
    public void AnIndexRespelledOnlyInCase_IsListedByTheIndexOnlyPreview()
    {
        const string t = "wpc_io2_case";
        const string before = "IX_Wpc_Io2_Case";
        const string after = "ix_wpc_io2_CASE";
        var mariaDb = Platform == Platform.MariaDb;
        Scenario([t], TableJson(t, columns: LabelColumn, indexes: LabelIndex(before)), TableJson(t, columns: LabelColumn, indexes: LabelIndex(after)),
            "index", [$"{t}.{after}"], mariaDb ? DropAndCreatePreview : ["wouldRename"], mariaDb ? DropAndCreateDeployed : ["renamed"],
            cmd => Assert.That(Scalar(cmd, "SELECT DISTINCT INDEX_NAME FROM INFORMATION_SCHEMA.STATISTICS"
                                          + $" WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}' AND LOWER(INDEX_NAME) = LOWER('{after}')"),
                Is.EqualTo(after), "the real deploy must have respelled the index"),
            renamedFrom: mariaDb ? null : before, renamedTo: mariaDb ? null : after, indexOnly: true,
            exactDeploy: mariaDb ? [$"index | {t}.{after.ToLowerInvariant()} | dropped", $"index | {t}.{after.ToLowerInvariant()} | created"]
                                 : [$"index | {t}.{after.ToLowerInvariant()} | renamed"]);
    }

    // IO3
    [Test]
    public void AChangedIndex_IsPreviewedAsADropAndACreateByTheIndexOnlyPreview()
    {
        const string t = "wpc_io3_changed";
        const string index = "IX_wpc_io3";
        const string columns = LabelColumn + """, { "Name": "`Code`", "DataType": "VARCHAR(20)", "Nullable": true }""";
        static string Index(string keys) => $$""", { "Name": "`{{index}}`", "IndexColumns": "{{keys}}", "Unique": false, "PrimaryKey": false }""";
        Scenario([t], TableJson(t, columns: columns, indexes: Index("`Label`")), TableJson(t, columns: columns, indexes: Index("`Label`,`Code`")),
            "index", [$"{t}.{index}"], DropAndCreatePreview, DropAndCreateDeployed,
            cmd => Assert.That(Scalar(cmd, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.STATISTICS"
                                          + $" WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{t}' AND INDEX_NAME = '{index}'"),
                Is.EqualTo("2"), "the real deploy must have re-created the index over both columns"),
            indexOnly: true, exactDeploy: [$"index | {t}.{index.ToLowerInvariant()} | dropped", $"index | {t}.{index.ToLowerInvariant()} | created"]);
    }

    // ---------------------------------------------------------------- M6: explicit ROW START / ROW END on a versioned table

    // M6
    [Test]
    public void AddingDeclaredRowStartAndRowEndColumnsToAVersionedTable_IsListedByThePreview()
    {
        if (Platform != Platform.MariaDb)
            Assert.Ignore("System versioning is MariaDB only.");
        if (MySqlServerVersion() < 1107)
            Assert.Ignore("Adding explicit ROW START / ROW END columns to a table with the implicit pair needs MariaDB 11.7; below it the deploy records a downgrade.");
        const string t = "wpc_m6_period";
        const string versioned = """, "IsSystemVersioned": true """;
        const string periodColumns = """
            , { "Name": "`rs`", "DataType": "TIMESTAMP(6)", "Nullable": false, "GeneratedAlways": "RowStart" }
            , { "Name": "`re`", "DataType": "TIMESTAMP(6)", "Nullable": false, "GeneratedAlways": "RowEnd" }
            """;
        Scenario([t], TableJson(t, options: versioned), TableJson(t, options: versioned, columns: periodColumns),
            "table", [t], ModifyPreview, ModifyDeployed,
            cmd => Assert.That(Scalar(cmd, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE()"
                                          + $" AND TABLE_NAME = '{t}' AND GENERATION_EXPRESSION IN ('ROW START', 'ROW END')"),
                Is.EqualTo("2"), "the real deploy must have added the declared ROW START / ROW END columns"),
            // The conversion rewrites history, so the deploy applies it only with SystemVersioningAlterHistory=KEEP.
            keepsHistory: true);
    }

    // ---------------------------------------------------------------- helpers

    // The deploys are what these tests cost, so the cases of one path (the full quench, the index-only one, and the full one
    // with the history opt-in, which is the session's) share a package and its four deploys. Each package, and the case
    // that stays alone, is a product of its own, because its tables stay for the reads of the tests that follow.
    private sealed record Case(string[] Tables, string Baseline, string Changed, bool IndexOnly, bool KeepsHistory, bool Alone);

    private sealed record Seen(List<AuditRow> Control, List<AuditRow> Preview, List<AuditRow> Deployed);

    private readonly List<string> _deployedTables = [];
    private SharedPackages<Case, Seen>? _packages;

    private SharedPackages<Case, Seen> Packages =>
        _packages ??= new SharedPackages<Case, Seen>(this, c => c.Tables, c => (c.IndexOnly, c.KeepsHistory), Deploy, nameof(EveryPackage_Deploys));

    [Test]
    public void EveryPackage_Deploys() =>
        Assert.That(Packages.All().Select(p => p.Failure), Has.All.Null, "each case of that package deployed alone instead");

    [OneTimeTearDown]
    public void DropTheTables()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        DropAll(cmd, _deployedTables);
    }

    private IDbConnection Open()
    {
        var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private List<Seen> Deploy(IReadOnlyList<Case> cases)
    {
        var (indexOnly, keepsHistory) = (cases[0].IndexOnly, cases[0].KeepsHistory);
        var product = Product + (cases[0].Alone ? " ALONE" : indexOnly ? " IO" : keepsHistory ? " KEEP" : "");
        var tables = cases.SelectMany(c => c.Tables).ToList();
        var baselineJson = Package(cases.Select(c => c.Baseline));
        var changedJson = Package(cases.Select(c => c.Changed));

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        DropAll(cmd, tables);
        // The index-only path (a template's IndexOnlyTableQuenches), called as the deploy calls it; the baseline is
        // always deployed by the full quench.
        void Quench(string json, bool whatIf)
        {
            if (!indexOnly)
            {
                RunTableQuenchProc(cmd, json, productName: product, whatIf: whatIf);
                return;
            }
            var call = $"CALL SchemaSmith_ParseTableJson('{_mainDb}', '{json.Replace("'", "''")}'); " +
                       $"CALL SchemaSmith_IndexOnlyQuench('{product}', '{_mainDb}', {(whatIf ? 1 : 0)}, 0, 1);";
            RetryingTransientConcurrency(() => { cmd.CommandText = call; cmd.ExecuteNonQuery(); });
        }
        var finished = false;
        try
        {
            RunTableQuenchProc(cmd, baselineJson, productName: product);
            // MariaDB refuses to alter a versioned table, or a column of one, without the history opt-in (4119).
            if (keepsHistory) Exec(cmd, "SET @ss_system_versioning_alter_history = 'KEEP'");

            ClearAudit(cmd);
            Quench(baselineJson, whatIf: true);
            var control = ReadAudit(cmd);

            ClearAudit(cmd);
            Quench(changedJson, whatIf: true);
            var preview = ReadAudit(cmd);

            ClearAudit(cmd);
            Quench(changedJson, whatIf: false);
            var deployed = ReadAudit(cmd);

            _deployedTables.AddRange(tables);
            finished = true;
            return cases.Select(c => new Seen(Naming(control, c.Tables), Naming(preview, c.Tables), Naming(deployed, c.Tables))).ToList();
        }
        finally
        {
            if (!finished) DropAll(cmd, tables);
        }
    }

    // The rows of expectedType with one of expectedNames must be exactly previewActions in the preview and exactly
    // deployedActions in the real deploy: a missing row, a duplicate, or a drop and create where a rename belongs all fail.
    // details: each listed option must be named by one row's Detail, in both modes. A rename names the new spelling and
    // carries the old one in Detail. alone deploys the case in a package of its own.
    private void Scenario(string[] tables, string baselineJson, string changedJson, string expectedType, string[] expectedNames,
        string[] previewActions, string[] deployedActions, Action<IDbCommand> assertChangeApplied,
        string[]? details = null, string? renamedFrom = null, string? renamedTo = null, bool keepsHistory = false,
        bool indexOnly = false, string[]? exactDeploy = null, bool alone = false)
    {
        var declared = new Case(tables, baselineJson, changedJson, indexOnly, keepsHistory, alone);
        if (Packages.Declares(declared, alone)) return;
        var (controlRows, preview, deployed) = alone ? Deploy([declared])[0] : Packages.SeenBy(declared);

        var expectedName = string.Join(" or ", expectedNames);
        var control = controlRows.Where(r => CountedActions.Contains(r.Action)).ToList();
        Assert.That(control, Is.Empty,
            "setup: previewing the unchanged baseline must count nothing for these tables, or the row asserted below could come from churn. Rows counted:\n"
            + Describe(control));

        var report = $"\nPreview rows:\n{Describe(preview)}\nDeploy rows:\n{Describe(deployed)}";
        TestContext.Out.WriteLine(report);
        // A server may store a table's name in lowercase.
        bool Names(AuditRow r) => r.Type == expectedType && expectedNames.Contains(r.Name, StringComparer.OrdinalIgnoreCase);
        var previewed = preview.Where(r => Names(r) && CountedActions.Contains(r.Action)).ToList();
        var applied = deployed.Where(r => Names(r) && AppliedActions.Contains(r.Action)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(previewed.Select(r => r.Action), Is.EquivalentTo(previewActions),
                $"the preview must list '{expectedType}' {expectedName} as exactly [{string.Join(", ", previewActions)}]." + report);
            Assert.That(applied.Select(r => r.Action), Is.EquivalentTo(deployedActions),
                $"the real deploy must record '{expectedType}' {expectedName} as exactly [{string.Join(", ", deployedActions)}]." + report);
            foreach (var option in details ?? [])
            {
                Assert.That(previewed.Count(r => (r.Detail ?? "").StartsWith(option, StringComparison.Ordinal)), Is.EqualTo(1),
                    $"one preview row must name the option {option} in its Detail." + report);
                Assert.That(applied.Count(r => (r.Detail ?? "").StartsWith(option, StringComparison.Ordinal)), Is.EqualTo(1),
                    $"one deploy row must name the option {option} in its Detail." + report);
            }
            // Every change the deploy records for these tables is one the preview listed, and nothing more.
            Assert.That(Twins(preview, tables, r => CountedActions.Contains(r.Action), PreviewToApplied),
                Is.EquivalentTo(Twins(deployed, tables, r => AppliedActions.Contains(r.Action), a => a)),
                "the preview and the real deploy must list the same changes for these tables." + report);
            if (exactDeploy != null)
                Assert.That(Twins(deployed, tables, r => AppliedActions.Contains(r.Action), a => a), Is.EquivalentTo(exactDeploy),
                    "the real deploy must record exactly these rows for these tables." + report);
            if (renamedFrom != null)
                foreach (var r in previewed.Concat(applied))
                {
                    Assert.That(r.Name, Does.EndWith("." + renamedTo), $"the {r.Action} row must name the new spelling {renamedTo}." + report);
                    Assert.That(r.Detail ?? "", Does.EndWith("." + renamedFrom), $"the {r.Action} row must carry the old spelling {renamedFrom} in Detail." + report);
                }
        });
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        assertChangeApplied(cmd);
    }

    private static string Package(IEnumerable<string> tableArrays) =>
        $"[{string.Join(",", tableArrays.Select(tables => tables.Trim().TrimStart('[').TrimEnd(']')))}]";

    // SharedPackages refuses a table name that is part of another case's, so a row naming a table is that case's.
    private static List<AuditRow> Naming(List<AuditRow> rows, string[] tables) => rows.Where(r => tables.Any(tb => NameHas(r, tb))).ToList();

    private static string TableJson(string table, string options = "", string columns = "", string indexes = "", string idExtra = "") => $$"""
        [ { "Name": "`{{table}}`"{{options}},
            "Columns": [ { "Name": "`Id`", "DataType": "INT", "Nullable": false{{idExtra}} }{{columns}} ],
            "Indexes": [ { "Name": "`PK_{{table}}`", "PrimaryKey": true, "IndexColumns": "`Id`" }{{indexes}} ] } ]
        """;

    private static string PreviewToApplied(string action) => action switch
    {
        "wouldCreate" => "created", "wouldModify" => "modified", "wouldRename" => "renamed",
        "wouldRebuild" => "rebuilt", "wouldChange" => "changed", "wouldDrop" => "dropped", _ => action
    };

    private static List<string> Twins(List<AuditRow> rows, string[] tables, Func<AuditRow, bool> counts, Func<string, string> action) =>
        rows.Where(r => counts(r) && tables.Any(tb => NameHas(r, tb)))
            .Select(r => $"{r.Type} | {r.Name.ToLowerInvariant()} | {action(r.Action)}").ToList();

    private static bool NameHas(AuditRow row, string fragment) => row.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase);

    private static string Describe(List<AuditRow> rows) =>
        rows.Count == 0 ? "  (no audit rows)" : string.Join("\n", rows.Select(r => $"  {r.Type} | {r.Name} | {r.Action}{(r.Detail == null ? "" : $" | {r.Detail}")}"));

    // SHOW CREATE TABLE without backticks or spaces around '=', upper-cased: MariaDB backticks engine-defined options
    // (`PAGE_COMPRESSED`=1) where MySQL does not, and the comparison should not depend on that.
    private static string NormalizedCreate(IDbCommand cmd, string table)
    {
        cmd.CommandText = $"SHOW CREATE TABLE `{table}`";
        using var reader = cmd.ExecuteReader();
        var ddl = reader.Read() ? reader.GetString(1) : "";
        return ddl.Replace("`", "").Replace(" = ", "=").ToUpperInvariant();
    }

    private static string Scalar(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private static void Exec(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void DropAll(IDbCommand cmd, IEnumerable<string> tables) =>
        Exec(cmd, "SET @ss_system_versioning_alter_history = NULL; " + string.Concat(tables.Select(t => $"DROP TABLE IF EXISTS `{t}`; ")));

    private static void ClearAudit(IDbCommand cmd) =>
        Exec(cmd, "DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");

    private static List<AuditRow> ReadAudit(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT ObjectType, ObjectName, ActionType, Detail FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() ORDER BY Id";
        using var reader = cmd.ExecuteReader();
        var rows = new List<AuditRow>();
        while (reader.Read())
            rows.Add(new AuditRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    private sealed record AuditRow(string Type, string Name, string Action, string? Detail);
}
