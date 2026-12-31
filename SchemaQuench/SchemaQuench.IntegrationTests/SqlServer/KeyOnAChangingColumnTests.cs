// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// SQL Server refuses most column changes while a key, an index, a check or a foreign key stands on the column. Each comes
/// off, the column changes and each goes back in one transaction, so no session and no stopped deploy finds the rule gone.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class KeyOnAChangingColumnTests : ObjectScriptDeployFixture
{
    private const string Table = "kcc_item", Child = "kcc_line", History = "kcc_item_history", Key = "kcc_key", Check = "ck_kcc", ForeignKey = "fk_kcc", ByHand = "kcc by] hand";
    private const string Between = """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""";
    private const string Primary = "\"PrimaryKey\": true, \"Unique\": true", Constraint = "\"Unique\": true, \"UniqueConstraint\": true", Index = "\"Unique\": true";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "KeyOnAChangingColumnProduct";

    [SetUp]
    [TearDown]
    public void DropThem()
    {
        Exec($"IF OBJECTPROPERTY(OBJECT_ID('dbo.{Table}'), 'TableTemporalType') = 2 ALTER TABLE [dbo].[{Table}] SET (SYSTEM_VERSIONING = OFF)");
        foreach (var table in new[] { Child, Table, History }) Exec($"DROP TABLE IF EXISTS [dbo].[{table}]");
    }

    private void WriteItem(string type, string key, bool clustered = false, bool nullable = false, string check = "", string more = "", string keyColumns = "[code]") =>
        WriteFile("Tables", Table + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Table}}]", {{more}}
              "Columns": [ { "Name": "[code]", "DataType": "{{type}}", "Nullable": {{(nullable ? "true" : "false")}} }, { "Name": "[note]", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ {{(key == "" ? "" : $$"""{ "Name": "[{{Key}}]", {{key}}, "Clustered": {{(clustered ? "true" : "false")}}, "IndexColumns": "{{keyColumns}}" }""")}} ],
              "CheckConstraints": [ {{(check == "" ? "" : $$"""{ "Name": "[{{Check}}]", "Expression": "{{check}}" }""")}} ] }
            """);

    private void WriteLine(string type) =>
        WriteFile("Tables", Child + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Child}}]",
              "Columns": [ { "Name": "[item]", "DataType": "{{type}}", "Nullable": false } ],
              "ForeignKeys": [ { "Name": "[{{ForeignKey}}]", "Columns": "[item]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Table}}]", "RelatedColumns": "[code]" } ] }
            """);

    // Another session's write between the two steps, or a deploy that stops there.
    private void WriteBetween(string sql) => WriteFile("Between", "write [ALWAYS].sql", sql);
    private static string Attempt(string sql) => $"BEGIN TRY {sql} END TRY BEGIN CATCH PRINT ERROR_MESSAGE() END CATCH";
    private const string Stop = "RAISERROR('stopped between the steps', 16, 1)";
    private static readonly string Duplicate = $"INSERT INTO [dbo].[{Table}] (code, note) VALUES (1, 99)";

    private long Rows(string where = "1 = 1") => Count($"SELECT COUNT(*) FROM [dbo].[{Table}] WHERE {where}");

    private string TypeOf(string table, string column) => Scalar(
        $"SELECT TYPE_NAME(user_type_id) + CASE WHEN TYPE_NAME(user_type_id) LIKE '%char' THEN CAST(max_length AS VARCHAR(10)) ELSE '' END FROM sys.columns WHERE object_id = OBJECT_ID('dbo.{table}') AND name = '{column}'")?.ToString();

    private string Shape(string index) => Scalar($"""
        SELECT CASE WHEN i.is_primary_key = 1 THEN 'primary key ' WHEN i.is_unique_constraint = 1 THEN 'constraint ' ELSE 'index ' END + LOWER(i.type_desc) COLLATE DATABASE_DEFAULT + CASE WHEN i.is_unique = 1 THEN ' unique' ELSE '' END
             + CASE WHEN i.is_disabled = 1 THEN ' disabled' ELSE '' END + CASE WHEN i.ignore_dup_key = 1 THEN ' ignores duplicates' ELSE '' END + ' fill ' + CAST(i.fill_factor AS VARCHAR(3)) + ' ' + ISNULL(i.filter_definition, '') COLLATE DATABASE_DEFAULT
             + (SELECT ' ' + c.name COLLATE DATABASE_DEFAULT + CASE WHEN ic.is_descending_key = 1 THEN ' desc' ELSE '' END + CASE WHEN ic.is_included_column = 1 THEN ' included' ELSE '' END FROM sys.index_columns ic
                  JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id ORDER BY ic.is_included_column, ic.key_ordinal FOR XML PATH(''))
          FROM sys.indexes i WHERE i.object_id = OBJECT_ID('dbo.{Table}') AND i.name = '{index}'
        """)?.ToString();

    private string ForeignKeyState() => Scalar($"SELECT CASE WHEN is_not_trusted = 1 OR is_disabled = 1 THEN 'not trusted' ELSE 'trusted' END FROM sys.foreign_keys WHERE name = '{ForeignKey}'")?.ToString();

    private bool Refused(string sql)
    {
        try { Exec(sql); return false; }
        catch (SqlException) { return true; }
    }

    [TestCase(Primary, true, "VARCHAR(50)", "VARCHAR(60)")]
    [TestCase(Constraint, false, "VARCHAR(50)", "VARCHAR(60)")]
    [TestCase(Index, false, "VARCHAR(50)", "VARCHAR(60)")]
    [TestCase(Primary, true, "INT", "BIGINT")]
    [TestCase(Primary, false, "INT", "BIGINT")]
    [TestCase(Constraint, false, "INT", "BIGINT")]
    [TestCase(Index, false, "INT", "BIGINT")]
    [TestCase(Index, true, "INT", "BIGINT")]
    public void AWriteBetweenTheSteps_FindsTheKeyOn(string key, bool clustered, string from, string to)
    {
        WritePackage(Between, "Between");
        WriteItem(from, key, clustered);
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code) VALUES (1)");
        var before = Shape(Key);
        WriteItem(to, key, clustered);
        WriteBetween(Attempt(Duplicate));

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows(), Is.EqualTo(1), "the duplicate is refused");
            Assert.That(run.Failure, Is.Null, "the deploy ends well");
            Assert.That(TypeOf(Table, "code"), Is.EqualTo(to.ToLowerInvariant().Replace("(", "").Replace(")", "")), "the column is changed");
            Assert.That(Shape(Key), Is.EqualTo(before));
        });
    }

    // Full-text statements cannot run in a transaction, so the full-text index waits for the key step; the key it uses does not.
    [Test]
    public void AKeyAFullTextIndexUses_IsOnBetweenTheSteps_AndTheFullTextIndexComesBack()
    {
        if (Count("SELECT CAST(FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') AS INT)") != 1) Assert.Ignore("full-text search is not installed");
        void Write(string type) => WriteFile("Tables", Table + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Table}}]",
              "Columns": [ { "Name": "[code]", "DataType": "{{type}}", "Nullable": false }, { "Name": "[note]", "DataType": "NVARCHAR(50)", "Nullable": true } ],
              "Indexes": [ { "Name": "[{{Key}}]", {{Index}}, "IndexColumns": "[code]" } ],
              "FullTextIndex": { "FullTextCatalog": "[FT_Catalog]", "KeyIndex": "[{{Key}}]", "ChangeTracking": "OFF", "Columns": "[note]" } }
            """);
        WritePackage(Between, "Between");
        Write("INT");
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code) VALUES (1)");
        Write("BIGINT");
        WriteBetween(Attempt(Duplicate));

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null, "the deploy ends well");
            Assert.That(TypeOf(Table, "code"), Is.EqualTo("bigint"), "the column is changed");
            Assert.That(Rows(), Is.EqualTo(1), "the duplicate is refused");
            Assert.That(Scalar($"SELECT i.name FROM sys.fulltext_indexes f JOIN sys.indexes i ON i.object_id = f.object_id AND i.index_id = f.unique_index_id WHERE f.object_id = OBJECT_ID('dbo.{Table}')"),
                Is.EqualTo(Key), "the full-text index is there, on its key");
        });
    }

    [TestCase(Primary)]
    [TestCase(Constraint)]
    [TestCase(Index)]
    public void ADeployStoppedBetweenTheSteps_LeavesTheKeyOn(string key)
    {
        WritePackage(Between, "Between");
        WriteItem("INT", key);
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code) VALUES (1)");
        WriteItem("BIGINT", key);
        WriteBetween(Stop);

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "set-up: the script stops the deploy");
            Assert.That(TypeOf(Table, "code"), Is.EqualTo("bigint"), "set-up: the column was changed first");
            Assert.That(Refused(Duplicate), Is.True, "a duplicate is refused after the stop");
        });
    }

    [Test]
    public void AChangeTheRowsRefuse_LeavesTheColumnAndTheKeyAsTheyWere()
    {
        WritePackage("");
        WriteItem("BIGINT", Primary);
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code) VALUES (1), (5000000000)");
        WriteItem("INT", Primary);

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "a value does not fit");
            Assert.That(TypeOf(Table, "code"), Is.EqualTo("bigint"));
            Assert.That(Refused(Duplicate), Is.True, "the old key still refuses a duplicate");
        });
    }

    [TestCase(Primary, "INT", "BIGINT")]
    [TestCase(Constraint, "INT", "BIGINT")]
    [TestCase(Primary, "VARCHAR(50)", "VARCHAR(60)")]
    public void AForeignKeyOnTheKey_IsOnBetweenTheSteps_AndTrusted(string key, string from, string to)
    {
        WritePackage(Between, "Between");
        WriteItem(from, key);
        WriteLine(from);
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code) VALUES (1)");
        Exec($"INSERT INTO [dbo].[{Child}] (item) VALUES (1)");
        WriteItem(to, key);
        WriteLine(to);
        WriteBetween(Attempt($"INSERT INTO [dbo].[{Child}] (item) VALUES (2)"));

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Count($"SELECT COUNT(*) FROM [dbo].[{Child}]"), Is.EqualTo(1), "a row with no parent is refused");
            Assert.That(run.Failure, Is.Null);
            Assert.That(ForeignKeyState(), Is.EqualTo("trusted"));
            Assert.That(TypeOf(Child, "item"), Is.EqualTo(to.ToLowerInvariant().Replace("(", "").Replace(")", "")));
        });
    }

    [Test]
    public void ASystemVersionedTable_KeepsItsKeyBetweenTheSteps_AndItsHistory()
    {
        const string versioned = "\"IsTemporal\": true, \"HistoryTableSchema\": \"[dbo]\", \"HistoryTableName\": \"[" + History + "]\",";
        WritePackage(Between, "Between");
        WriteItem("INT", Primary, more: versioned);
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code, note) VALUES (1, 1)");
        Exec($"UPDATE [dbo].[{Table}] SET note = 2");
        WriteItem("BIGINT", Primary, more: versioned);
        WriteBetween(Attempt(Duplicate));

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows(), Is.EqualTo(1), "the duplicate is refused");
            Assert.That(run.Failure, Is.Null);
            Assert.That(TypeOf(Table, "code"), Is.EqualTo("bigint"));
            Assert.That(Count($"SELECT COUNT(*) FROM [dbo].[{Table}] FOR SYSTEM_TIME ALL"), Is.EqualTo(2), "the row and its history");
        });
    }

    [TestCase("INT IDENTITY(1,1)", "INT")]
    [TestCase("INT", "INT IDENTITY(1,1)")]
    public void AColumnThatGainsOrLosesIdentity_KeepsItsKeyAndCheckBetweenTheSteps(string from, string to)
    {
        WritePackage(Between, "Between");
        WriteItem(from, Primary, check: "[code] > 0");
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] {(from == "INT" ? "(code) VALUES (1)" : "DEFAULT VALUES")}");
        WriteItem(to, Primary, check: "[code] > 0");
        var on = to == "INT" ? "" : $"SET IDENTITY_INSERT [dbo].[{Table}] ON; ";
        var off = to == "INT" ? "" : $"; SET IDENTITY_INSERT [dbo].[{Table}] OFF";
        WriteBetween($"{on}{Attempt(Duplicate)} {Attempt($"INSERT INTO [dbo].[{Table}] (code) VALUES (-1)")}{off}");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows("note = 99"), Is.Zero, "the duplicate is refused");
            Assert.That(Rows("code = -1"), Is.Zero, "so is the row the check forbids");
            Assert.That(run.Failure, Is.Null);
            Assert.That(Count($"SELECT COUNT(*) FROM sys.identity_columns WHERE object_id = OBJECT_ID('dbo.{Table}')"), Is.EqualTo(to == "INT" ? 0 : 1), "the column is changed");
        });
    }

    [TestCase("CREATE UNIQUE INDEX {0} ON {1} (code)", false)]
    [TestCase("ALTER TABLE {1} ADD CONSTRAINT {0} UNIQUE (code)", false)]
    [TestCase("ALTER TABLE {1} ADD CONSTRAINT {0} UNIQUE (code)", true)]
    [TestCase("CREATE INDEX {0} ON {1} (note DESC) INCLUDE (code) WHERE note > 5 WITH (FILLFACTOR = 70)", false)]
    [TestCase("CREATE INDEX {0} ON {1} (note DESC) INCLUDE (code) WHERE note > 5 WITH (FILLFACTOR = 70)", true)]
    [TestCase("CREATE UNIQUE INDEX {0} ON {1} (note) WHERE code > 5", false)]
    [TestCase("CREATE UNIQUE CLUSTERED INDEX {0} ON {1} (code) WITH (IGNORE_DUP_KEY = ON)", false)]
    [TestCase("CREATE INDEX {0} ON {1} (code); ALTER INDEX {0} ON {1} DISABLE", false)]
    public void WhatThePackageDoesNotDeclare_ComesBackAsItWas(string byHand, bool preventDrop)
    {
        WritePackage("");
        WriteItem("INT", "");
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code, note) VALUES (1, 1)");
        Exec(string.Format(byHand, $"[{ByHand.Replace("]", "]]")}]", $"[dbo].[{Table}]"));
        var before = Shape(ByHand);
        WriteItem("BIGINT", "");

        Deploy(preventDrop: preventDrop);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.Not.Null, "set-up");
            Assert.That(TypeOf(Table, "code"), Is.EqualTo("bigint"));
            Assert.That(Shape(ByHand), Is.EqualTo(before));
        });
    }

    [Test]
    public void UnderRequire_AnIndexThePackageDoesNotDeclare_ComesBackBuiltOnline()
    {
        const string require = "\"OnlineApply\": \"Require\",";
        WritePackage("");
        WriteItem("INT", "", more: require);
        Deploy();
        Exec($"CREATE UNIQUE INDEX [{ByHand.Replace("]", "]]")}] ON [dbo].[{Table}] (code)");
        var before = Shape(ByHand);
        WriteItem("BIGINT", "", more: require);

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Shape(ByHand), Is.EqualTo(before));
            Assert.That(run.Audit.Where(r => r.ObjectName.Contains("kcc by") && r.Action == "created").Select(r => r.Mode), Is.EqualTo(new[] { "online" }), run.DescribeAudit());
        });
    }

    [Test]
    public void WithDropUnknownIndexes_WhatThePackageDoesNotDeclare_IsDropped()
    {
        WritePackage("");
        WriteItem("INT", "");
        Deploy();
        Exec($"CREATE UNIQUE INDEX [{ByHand.Replace("]", "]]")}] ON [dbo].[{Table}] (code)");
        WriteItem("BIGINT", "");

        Deploy(dropUnknownIndexes: true);

        Assert.That(Shape(ByHand), Is.Null);
    }

    [TestCase(Primary, "INT", "BIGINT", 1)]
    [TestCase(Index, "VARCHAR(50)", "VARCHAR(60)", 0)]
    public void ThePreview_CountsTheKeyOnce_AndNotAtAllWhereItStays(string key, string from, string to, int times)
    {
        WritePackage("");
        WriteItem(from, key);
        Deploy();
        WriteItem(to, key);

        var preview = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Audit.Count(r => r.ObjectName.Contains(Key) && r.Action == "wouldDrop"), Is.EqualTo(times), preview.DescribeAudit());
            Assert.That(preview.Audit.Count(r => r.ObjectName.Contains(Key) && r.Action == "wouldCreate"), Is.EqualTo(times), preview.DescribeAudit());
            Assert.That(TypeOf(Table, "code"), Is.EqualTo(from.ToLowerInvariant().Replace("(", "").Replace(")", "")), "nothing is changed");
        });
    }

    // Under Prefer the change gives up its online form for the transaction; under Require it stays online, and the log says
    // which rules are off meanwhile.
    [TestCase("Prefer", false)]
    [TestCase("Prefer", true)]
    [TestCase("Require", false)]
    [TestCase("Require", true)]
    public void WithOnlineApply_PreferKeepsTheRulesOn_AndRequireNamesTheOnesThatAreOff(string online, bool checkOnly)
    {
        const string checkedCode = "[code] > 0";
        var on = $"\"OnlineApply\": \"{online}\",";
        WritePackage(Between, "Between");
        WriteItem("INT", checkOnly ? "" : Primary, check: checkedCode, more: on);
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code) VALUES (1)");
        WriteItem("BIGINT", checkOnly ? "" : Primary, check: checkedCode, more: on);
        if (online == "Prefer") WriteBetween(Attempt(checkOnly ? $"INSERT INTO [dbo].[{Table}] (code) VALUES (-1)" : Duplicate));

        var run = Deploy(expectSuccess: false);

        var warning = run.Log.FirstOrDefault(l => l.Contains("off while the columns change"));
        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null);
            Assert.That(Rows(), Is.EqualTo(1), "the row a rule refuses is refused");
            Assert.That(TypeOf(Table, "code"), Is.EqualTo("bigint"));
            Assert.That(Count($"SELECT COUNT(*) FROM sys.check_constraints WHERE name = '{Check}' AND is_not_trusted = 0"), Is.EqualTo(1));
            Assert.That(checkOnly || Shape(Key) != null, Is.True, "the key is there at the end");
            Assert.That(run.Audit.Where(r => r.ObjectName.EndsWith("[code]") && r.Action == "modified").Select(r => r.Mode), Is.EqualTo(new[] { online == "Prefer" ? "unavailable" : "online" }), run.DescribeAudit());
            if (online == "Prefer")
            {
                Assert.That(warning, Is.Null);
                Assert.That(run.Log, Has.Some.Contains("(offline: a " + (checkOnly ? "check" : "key, foreign key or check") + " on a changing column comes off and back in the same transaction"));
            }
            else
            {
                Assert.That(warning, Does.Contain($"[dbo].[{Table}].[{Check}]"));
                Assert.That(warning, checkOnly ? Does.Not.Contain(Key) : Does.Contain($"[dbo].[{Table}].[{Key}]"));
            }
        });
    }

    [Test]
    public void BesideATableUnderRequire_AnotherTablesKeyStaysOn_AndOnlyTheFirstIsNamed()
    {
        void WriteRequired(string type) => WriteFile("Tables", Child + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Child}}]", "OnlineApply": "Require", "Columns": [ { "Name": "[item]", "DataType": "{{type}}", "Nullable": false } ],
              "Indexes": [ { "Name": "[pk_{{Child}}]", {{Primary}}, "Clustered": true, "IndexColumns": "[item]" } ] }
            """);
        WritePackage(Between, "Between");
        WriteItem("INT", Primary, check: "[code] > 0");
        WriteRequired("INT");
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code) VALUES (1)");
        WriteItem("BIGINT", Primary, check: "[code] > 0");
        WriteRequired("BIGINT");
        WriteBetween(Attempt(Duplicate));

        var run = Deploy(expectSuccess: false);

        var warning = run.Log.FirstOrDefault(l => l.Contains("off while the columns change"));
        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null);
            Assert.That(Rows(), Is.EqualTo(1), "the duplicate is refused");
            Assert.That(TypeOf(Table, "code") + TypeOf(Child, "item"), Is.EqualTo("bigintbigint"));
            Assert.That(run.Audit.Where(r => r.ObjectName.EndsWith("[item]") && r.Action == "modified").Select(r => r.Mode), Is.EqualTo(new[] { "online" }), run.DescribeAudit());
            Assert.That(warning, Does.Contain($"[dbo].[{Child}].[pk_{Child}]").And.Not.Contain(Table));
            Assert.That(run.Audit.Count(r => r.ObjectName.Contains(Key)), Is.EqualTo(2), "one drop and one create of the other key: " + run.DescribeAudit());
        });
    }

    [Test]
    public void AKeyWhoseOwnColumnsChangeToo_IsReplacedByTheDeclaredOne_AndTheOldOneRefusesUntilThen()
    {
        WritePackage(Between, "Between");
        WriteItem("INT", Index);
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code, note) VALUES (1, 1)");
        WriteItem("BIGINT", Index + ", \"FillFactor\": 80", keyColumns: "[code],[note]");
        WriteBetween(Attempt(Duplicate));

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null);
            Assert.That(Rows(), Is.EqualTo(1), "the old key refuses the duplicate");
            Assert.That(Shape(Key), Is.EqualTo("index nonclustered unique fill 80  code note"));
            Assert.That(run.Audit.Where(r => r.ObjectName.Contains(Key)).Select(r => r.Action), Is.EquivalentTo(new[] { "dropped", "created" }), run.DescribeAudit());
        });
    }

    [Test]
    public void AChangeThatMakesRowsCollideUnderAKeyThePackageDoesNotDeclare_FailsAndChangesNothing()
    {
        WritePackage("");
        WriteItem("DATETIME2(7)", "");
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code) VALUES ('2026-01-01 10:00:00.1'), ('2026-01-01 10:00:00.2')");
        Exec($"CREATE UNIQUE INDEX [{ByHand.Replace("]", "]]")}] ON [dbo].[{Table}] (code)");
        var before = Shape(ByHand);
        WriteItem("DATE", "");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the two times are one date");
            Assert.That(TypeOf(Table, "code"), Is.EqualTo("datetime2"));
            Assert.That(Rows(), Is.EqualTo(2));
            Assert.That(Shape(ByHand), Is.EqualTo(before));
        });
    }

    [Test]
    public void AnUndeclaredIndexTheNewTypeCannotHave_GoesWithAWarning()
    {
        WritePackage("");
        WriteItem("VARCHAR(50)", "");
        Deploy();
        Exec($"CREATE INDEX [{ByHand.Replace("]", "]]")}] ON [dbo].[{Table}] (code)");
        WriteItem("VARCHAR(MAX)", "");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Shape(ByHand), Is.Null);
            Assert.That(run.Log, Has.Some.Contains("was dropped and is not made again: the package does not declare it, and a column of its key changes to a type that no index key can have"));
        });
    }

    [Test]
    public void AForeignKeyThePackageDoesNotDeclare_ComesBackWithItsStateAndActions()
    {
        const string keep = "\"DropForeignKeysRemovedFromProduct\": false,";
        WritePackage(Between, "Between");
        WriteItem("INT", Primary, more: keep);
        Deploy();
        Exec($"ALTER TABLE [dbo].[{Table}] ADD CONSTRAINT [{ForeignKey}] FOREIGN KEY (code) REFERENCES [dbo].[{Table}] (code)");
        Exec($"ALTER TABLE [dbo].[{Table}] NOCHECK CONSTRAINT [{ForeignKey}]");
        WriteItem("BIGINT", Primary, more: keep);
        WriteBetween($"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = '{ForeignKey}' AND is_disabled = 1) {Stop}");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null, "it is there, and off as it was, between the steps: " + string.Join("\n", run.Log));
            Assert.That(ForeignKeyState(), Is.EqualTo("not trusted"));
            Assert.That(Count("SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys"), Is.Zero, "no record stays behind");
        });
    }

    // Everything the catalog holds about an index that this server can build, read before and after.
    [Test]
    public void AnIndexWithOptionsAndDescriptions_ComesBackWithAllOfThem()
    {
        WritePackage("");
        WriteItem("INT", "");
        Deploy();
        Exec($"INSERT INTO [dbo].[{Table}] (code, note) VALUES (1, 1)");
        Exec($"ALTER TABLE [dbo].[{Table}] ADD CONSTRAINT [{Key}] UNIQUE NONCLUSTERED (code DESC) WITH (PAD_INDEX = ON, FILLFACTOR = 60, DATA_COMPRESSION = PAGE, ALLOW_PAGE_LOCKS = OFF, STATISTICS_NORECOMPUTE = ON)");
        Exec($"EXEC sys.sp_addextendedproperty N'MS_Description', N'the constraint''s', N'SCHEMA', N'dbo', N'TABLE', N'{Table}', N'CONSTRAINT', N'{Key}'");
        Exec($"EXEC sys.sp_addextendedproperty N'MS_Description', N'the index''s', N'SCHEMA', N'dbo', N'TABLE', N'{Table}', N'INDEX', N'{Key}'");
        Exec($"CREATE NONCLUSTERED COLUMNSTORE INDEX [cs_kcc] ON [dbo].[{Table}] (note, code)");
        string Options() => Scalar($"""
            SELECT (SELECT i.name, i.type_desc, i.is_padded, i.fill_factor, i.allow_page_locks, i.allow_row_locks, i.is_unique_constraint, p.data_compression_desc, st.no_recompute,
                           (SELECT COL_NAME(ic.object_id, ic.column_id) c, ic.is_descending_key d, ic.is_included_column n FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id ORDER BY ic.index_column_id FOR XML PATH('k'), TYPE),
                           (SELECT ep.class, CAST(ep.value AS NVARCHAR(200)) v FROM sys.extended_properties ep
                             WHERE (ep.class = 7 AND ep.major_id = i.object_id AND ep.minor_id = i.index_id)
                                OR (ep.class = 1 AND ep.major_id = (SELECT kc.object_id FROM sys.key_constraints kc WHERE kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id)) ORDER BY ep.class FOR XML PATH('e'), TYPE)
                      FROM sys.indexes i JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id LEFT JOIN sys.stats st ON st.object_id = i.object_id AND st.stats_id = i.index_id
                     WHERE i.object_id = OBJECT_ID('dbo.{Table}') ORDER BY i.name FOR XML PATH('i'))
            """)?.ToString();
        var before = Options();
        WriteItem("BIGINT", "");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(before, Does.Contain("PAGE").And.Contain("the index's").And.Contain("COLUMNSTORE"), "set-up");
            Assert.That(TypeOf(Table, "code"), Is.EqualTo("bigint"));
            Assert.That(Options(), Is.EqualTo(before));
        });
    }
}
