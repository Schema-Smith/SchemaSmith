// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class DestructiveChangeTests : DestructiveChangeSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "DestructiveChangeProduct";
    protected override string MakeStatistics => "CREATE STATISTICS dc_st ON dbo.dc_kept (b)";

    protected override string TableJson(string table, params string[] columns) => $$"""
        { "Schema": "[dbo]", "Name": "[{{table}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT IDENTITY(1, 1)", "Nullable": false }{{string.Concat(columns.Select(c => $", {{ \"Name\": \"[{c}]\", \"DataType\": \"INT\", \"Nullable\": true }}"))}} ],
          "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
        """;
    protected override string TableFileName(string table) => $"dbo.{table}.json";
    protected override string Qualified(string table) => $"dbo.{table}";
    protected override string Insert(string table, string column, int value) => $"INSERT dbo.{table} ({column}) VALUES ({value})";
    protected override string Drop(string table) => $"DROP TABLE IF EXISTS dbo.{table}";
    protected override bool ColumnExists(string table, string column) => Count($"SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{table}') AND [name] = '{column}'") == 1;
    protected override long SumOf(string table, string column) => Convert.ToInt64(Scalar($"SELECT SUM({column}) FROM dbo.{table}"));
    protected override long RowCount(string table) => Count($"SELECT COUNT(*) FROM dbo.{table}");

    // The step refuses the column's drop itself, after the audit has named both changes.
    [Test]
    public void AColumnAViewIsBoundTo_IsReportedAsStillThere_AndSoIsTheTableTheStepNeverReached()
    {
        const string view = "dc_bound";
        Exec($"EXEC(N'CREATE VIEW dbo.{view} WITH SCHEMABINDING AS SELECT id, b FROM dbo.{Kept}')");
        try
        {
            StopDeclaringColumnBAndTableGone();
            var result = Deploy(expectSuccess: false, dropRemovedTables: true, settings: Policy("warn"));

            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Does.Contain("SCHEMABINDING"));
                Assert.That(ColumnExists(Kept, "b"), Is.True);
                Assert.That(RowCount(Gone), Is.EqualTo(1));
                Assert.That(result.Audit.Where(r => r.Action == "destructive").Select(r => $"{r.ObjectName} {r.Mode}"),
                    Is.EquivalentTo(new[] { $"{Qualified(Kept)}.b stillThere", $"{Qualified(Gone)} stillThere" }));
                Assert.That(result.Log, Has.None.Contains("Destructive change"), "no line says that either is dropped");
                Assert.That(result.Audit.Where(r => r.Action == "dropped" && r.ObjectType is "table" or "column"), Is.Empty);
            });
        }
        finally { Exec($"DROP VIEW IF EXISTS dbo.{view}"); }
    }

    // A table the rebuild policy elects (for its changed column) is rebuilt from its declared columns, so a column it stops
    // declaring goes with the rebuild: the policy must judge that change before the rebuild runs, not after it.
    [Test]
    public void UnderFail_ATableElectedForRebuild_IsRefusedAndKeepsItsColumn()
    {
        const string rebuilt = "dc_rebuilt";
        static string Json(string vType, bool withW) => $$"""
            { "Schema": "[dbo]", "Name": "[{{rebuilt}}]", "RebuildPolicy": { "Mode": "ALWAYS" },
              "Columns": [ { "Name": "[id]", "DataType": "INT IDENTITY(1, 1)", "Nullable": false }, { "Name": "[v]", "DataType": "{{vType}}", "Nullable": true }{{(withW ? ", { \"Name\": \"[w]\", \"DataType\": \"INT\", \"Nullable\": true }" : "")}} ],
              "Indexes": [ { "Name": "[PK_{{rebuilt}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """;
        Exec($"DROP TABLE IF EXISTS dbo.{rebuilt}");
        try
        {
            WritePackage("");
            WriteFile("Tables", $"dbo.{rebuilt}.json", Json("INT", withW: true));
            WriteFile("Tables", TableFileName(Kept), TableJson(Kept, "a", "b"));
            WriteFile("Tables", TableFileName(Gone), TableJson(Gone, "a"));
            Deploy();
            Exec($"INSERT dbo.{rebuilt} (v, w) VALUES (1, 7)");

            WriteFile("Tables", $"dbo.{rebuilt}.json", Json("BIGINT", withW: false));
            var result = Deploy(expectSuccess: false, settings: Policy("fail"));

            Assert.That(result.Failure, Is.Not.Null, "the deploy must be refused; it ran the rebuild instead");
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure!.Error, Does.Contain("Destructive change refused").And.Contain($"dbo.{rebuilt}.w"), result.Failure.Error);
                Assert.That(ColumnExists(rebuilt, "w"), Is.True, "the rebuild did not run");
                Assert.That(SumOf(rebuilt, "w"), Is.EqualTo(7), "the column keeps its values");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{rebuilt}");
        }
    }

    // The versioning was switched off before the policy was asked, so a refused deploy left the table without a history.
    [Test]
    public void UnderFail_ARefusedDeploy_LeavesSystemVersioningOn()
    {
        if (Convert.ToInt32(Scalar("SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))")) < 13) Assert.Ignore("System versioning is SQL Server 2016.");
        const string versioned = "dc_versioned";
        static string Json(bool temporal) => $$"""
            { "Schema": "[dbo]", "Name": "[{{versioned}}]", "IsTemporal": {{(temporal ? "true, \"HistoryTableSchema\": \"[dbo]\", \"HistoryTableName\": \"[dc_versioned_History]\"" : "false")}},
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[v]", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "[PK_{{versioned}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """;
        const string drop = $"IF OBJECTPROPERTY(OBJECT_ID('dbo.{versioned}'), 'TableTemporalType') = 2 ALTER TABLE dbo.{versioned} SET (SYSTEM_VERSIONING = OFF); DROP TABLE IF EXISTS dbo.{versioned}; DROP TABLE IF EXISTS dbo.dc_versioned_History;";
        Exec(drop);
        try
        {
            WritePackage("");
            WriteFile("Tables", $"dbo.{versioned}.json", Json(temporal: true));
            Deploy();
            Exec($"INSERT dbo.{versioned} (id, v) VALUES (1, 1)");
            Exec($"UPDATE dbo.{versioned} SET v = 2");

            WriteFile("Tables", $"dbo.{versioned}.json", Json(temporal: false));
            var result = Deploy(expectSuccess: false, settings: Policy("fail"));

            Assert.That(result.Failure, Is.Not.Null, "the period columns go, so the deploy must be refused");
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure!.Error, Does.Contain("Destructive change refused"), result.Failure.Error);
                Assert.That(Count($"SELECT OBJECTPROPERTY(OBJECT_ID('dbo.{versioned}'), 'TableTemporalType')"), Is.EqualTo(2), "the table is still system-versioned");
                Assert.That(result.Audit.Where(a => a.ObjectType == "temporal"), Is.Empty, "and the summary does not say otherwise");
            });

            Deploy();
            Assert.That(Count($"SELECT OBJECTPROPERTY(OBJECT_ID('dbo.{versioned}'), 'TableTemporalType')"), Is.Zero, "without the policy the file's false is carried out");
        }
        finally
        {
            Exec(drop);
        }
    }

    // The schema-bound view over the column was dropped before the policy was asked, and a refused deploy never put it back.
    [Test]
    public void UnderFail_ARefusedDeploy_LeavesASchemaBoundViewOverTheColumn()
    {
        const string view = "vw_dc_typed";
        Exec($"DROP VIEW IF EXISTS dbo.{view}");
        void Write(string type)
        {
            WritePackage("""{ "FolderPath": "Bound", "QuenchSlot": "AfterTablesObjects", "ObjectType": "SchemaBoundViews" }""", "Bound");
            WriteFile("Tables", $"dbo.{Typed}.json", TypedJson(type));
            WriteFile("Bound", $"{view}.sql", $"SET ANSI_NULLS ON\r\nSET QUOTED_IDENTIFIER ON\r\nGO\r\nCREATE OR ALTER VIEW dbo.{view} WITH SCHEMABINDING AS SELECT id, v FROM dbo.{Typed}\r\nGO\r\n");
        }
        Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        try
        {
            Write("DATETIME2(7)");
            Deploy();
            Write("DATE");

            var result = Deploy(expectSuccess: false, dropSchemaBoundDependents: true, settings: Policy("fail"));

            Assert.That(result.Failure, Is.Not.Null, "a time is lost, so the deploy must be refused");
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure!.Error, Does.Contain("Destructive change refused"), result.Failure.Error);
                Assert.That(Count($"SELECT COUNT(*) FROM sys.views WHERE [name] = '{view}'"), Is.EqualTo(1), "the view is still there");
            });
        }
        finally
        {
            Exec($"DROP VIEW IF EXISTS dbo.{view}");
        }
    }

    // H3 slice B: a type change that loses values silently, and a plain column replaced by a computed or identity one.

    private const string Typed = "dc_typed";

    private void DeployTyped(string type, string value)
    {
        Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        WritePackage("");
        WriteFile("Tables", $"dbo.{Typed}.json", TypedJson(type));
        Deploy();
        Exec($"INSERT dbo.{Typed} (v) VALUES ({value})");
    }

    private static string TypedJson(string type, string extra = "") => $$"""
        { "Schema": "[dbo]", "Name": "[{{Typed}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT IDENTITY(1, 1)", "Nullable": false },
                       { "Name": "[v]", "DataType": "{{type}}", "Nullable": true{{extra}} } ],
          "Indexes": [ { "Name": "[PK_{{Typed}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
        """;

    private string ValueOfV() => Scalar($"SELECT CONVERT(NVARCHAR(100), v, 121) FROM dbo.{Typed}")?.ToString();

    [TestCase("DECIMAL(18,4)", "1.2345", "DECIMAL(18,2)")]
    [TestCase("DATETIME2(7)", "'2020-01-01 10:00:00.1234567'", "DATE")]
    [TestCase("NVARCHAR(20)", "N'\u03A9mega'", "VARCHAR(20)")]
    [TestCase("FLOAT", "1.75", "INT")]
    [TestCase("VARCHAR(20)", "'1.555'", "DECIMAL(10,2)")]
    [TestCase("VARCHAR(30)", "'2024-01-01T10:00:00'", "DATE")]
    public void UnderFail_ATypeChangeThatLosesValuesIsRefusedAndTheValueKept(string from, string value, string to)
    {
        DeployTyped(from, value);
        var before = ValueOfV();
        WriteFile("Tables", $"dbo.{Typed}.json", TypedJson(to));
        try
        {
            var result = Deploy(expectSuccess: false, settings: new System.Collections.Generic.Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = "fail" });
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Does.Contain($"dbo.{Typed}.v").And.Contain(to), result.Failure?.Error);
                Assert.That(ValueOfV(), Is.EqualTo(before), "the value is untouched");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        }
    }

    [TestCase("INT", "5", "BIGINT")]
    [TestCase("VARCHAR(10)", "'abc'", "VARCHAR(50)")]
    [TestCase("DECIMAL(10,2)", "1.25", "DECIMAL(12,2)")]
    [TestCase("VARCHAR(10)", "'abc'", "NVARCHAR(10)")]
    public void UnderFail_AWideningTypeChangeGoesAhead(string from, string value, string to)
    {
        DeployTyped(from, value);
        WriteFile("Tables", $"dbo.{Typed}.json", TypedJson(to));
        try
        {
            var result = Deploy(settings: new System.Collections.Generic.Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = "fail" });
            Assert.That(result.Audit.Where(r => r.Action == "destructive"), Is.Empty);
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        }
    }

    [Test]
    public void UnderFail_APlainColumnReplacedByAComputedOneIsRefused()
    {
        DeployTyped("INT", "41");
        WriteFile("Tables", $"dbo.{Typed}.json", TypedJson("INT", ", \"ComputedExpression\": \"[id] + 1\""));
        try
        {
            var result = Deploy(expectSuccess: false, settings: new System.Collections.Generic.Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = "fail" });
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Does.Contain($"dbo.{Typed}.v").And.Contain("replaced"), result.Failure?.Error);
                Assert.That(ValueOfV(), Is.EqualTo("41"), "the stored value is kept");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        }
    }

    private static System.Collections.Generic.Dictionary<string, string> Fail() => new() { ["Target:DestructiveChangePolicy"] = "fail" };

    // #930: the alias type's own name matched no type the check knows, so every change to one read as a loss.
    [TestCase("VARCHAR(10)", "'abc'", "VARCHAR(10)", "[dbo].[dc_Alias]")]
    [TestCase("VARCHAR(10)", "'abc'", "NVARCHAR(20)", "dbo.dc_Alias")]
    [TestCase("INT", "5", "BIGINT", "[dc_Alias]")]
    [TestCase("DECIMAL(10,2)", "1.25", "DECIMAL(12,2)", "[dbo].[dc_Alias]")]
    public void UnderFail_AChangeToAnAliasTypeThatHoldsEveryValueGoesAhead(string from, string value, string aliasOf, string declared)
    {
        Exec($"DROP TABLE IF EXISTS dbo.{Typed}; DROP TYPE IF EXISTS dbo.dc_Alias; EXEC('CREATE TYPE dbo.dc_Alias FROM {aliasOf}')");
        try
        {
            DeployTyped(from, value);
            var before = ValueOfV();
            WriteFile("Tables", $"dbo.{Typed}.json", TypedJson(declared));
            var result = Deploy(settings: Fail());
            Assert.Multiple(() =>
            {
                Assert.That(ValueOfV(), Is.EqualTo(before));
                Assert.That(Scalar($"SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{Typed}') AND [name] = 'v'")?.ToString(), Is.EqualTo("dc_Alias"), "the change was made");
                Assert.That(result.Audit.Where(r => r.Action == "destructive"), Is.Empty);
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}; DROP TYPE IF EXISTS dbo.dc_Alias");
        }
    }

    [Test]
    public void UnderWarn_AChangeToAnAliasTypeThatHoldsEveryValue_IsNotWarnedOf()
    {
        Exec($"DROP TABLE IF EXISTS dbo.{Typed}; DROP TYPE IF EXISTS dbo.dc_Alias; EXEC('CREATE TYPE dbo.dc_Alias FROM VARCHAR(10)')");
        try
        {
            DeployTyped("VARCHAR(10)", "'abc'");
            WriteFile("Tables", $"dbo.{Typed}.json", TypedJson("[dbo].[dc_Alias]"));
            var result = Deploy(settings: Policy("warn"));
            Assert.Multiple(() =>
            {
                Assert.That(Scalar($"SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{Typed}') AND [name] = 'v'")?.ToString(), Is.EqualTo("dc_Alias"));
                Assert.That(result.Log, Has.None.Contains("Destructive change"));
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}; DROP TYPE IF EXISTS dbo.dc_Alias");
        }
    }

    [TestCase("DECIMAL(18,4)", "1.2345", "DECIMAL(18,2)")]
    [TestCase("NVARCHAR(20)", "N'\u03A9mega'", "VARCHAR(20)")]
    public void UnderFail_AChangeToAnAliasTypeThatLosesValuesIsRefused_AndNamesTheAlias(string from, string value, string aliasOf)
    {
        Exec($"DROP TABLE IF EXISTS dbo.{Typed}; DROP TYPE IF EXISTS dbo.dc_Alias; EXEC('CREATE TYPE dbo.dc_Alias FROM {aliasOf}')");
        try
        {
            DeployTyped(from, value);
            var before = ValueOfV();
            WriteFile("Tables", $"dbo.{Typed}.json", TypedJson("[dbo].[dc_Alias]"));
            var result = Deploy(expectSuccess: false, settings: Fail());
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Does.Contain($"dbo.{Typed}.v").And.Contain("dc_Alias"));
                Assert.That(ValueOfV(), Is.EqualTo(before));
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}; DROP TYPE IF EXISTS dbo.dc_Alias");
        }
    }

    // #924: the word IDENTITY inside a type's name read as the option, so any change to the column dropped it and its values.
    [TestCase("dc_IdentityCode")]
    [TestCase("dc Row Identity")]
    [TestCase("dc ROWGUIDCOL")]
    [TestCase("dc NOT FOR REPLICATION x")]
    public void AColumnWhoseTypeNameHoldsAnOptionsWord_KeepsItsValuesWhenItChanges(string typeName)
    {
        Exec($"DROP TABLE IF EXISTS dbo.{Typed}; DROP TYPE IF EXISTS dbo.[{typeName}]; EXEC('CREATE TYPE dbo.[{typeName}] FROM NVARCHAR(30)')");
        try
        {
            DeployTyped($"[dbo].[{typeName}]", "N'kept'");
            foreach (var nullable in new[] { "false", "true" })
            {
                WriteFile("Tables", $"dbo.{Typed}.json", TypedJson($"[dbo].[{typeName}]").Replace("\"Nullable\": true", $"\"Nullable\": {nullable}"));
                var result = Deploy();
                Assert.Multiple(() =>
                {
                    Assert.That(ValueOfV(), Is.EqualTo("kept"), $"changed to Nullable {nullable}");
                    Assert.That(Count($"SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{Typed}') AND [name] = 'v' AND is_nullable = {(nullable == "true" ? 1 : 0)}"), Is.EqualTo(1),
                        $"the change to Nullable {nullable} was made");
                    Assert.That(result.Audit.Where(r => r.Action == "destructive"), Is.Empty);
                });
            }

            var again = Deploy();
            Assert.That(again.Audit.Where(r => r.ObjectName?.Contains(Typed) == true).Select(r => r.Action), Is.Empty, "a second deploy changes nothing");
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}; DROP TYPE IF EXISTS dbo.[{typeName}]");
        }
    }

    // #924, for an XML schema collection.
    [Test]
    public void AColumnWhoseXmlCollectionIsNamedWithTheWordIdentity_KeepsItsValuesWhenItChanges()
    {
        const string collection = "dc_IdentityDocs";
        void DropThem() => Exec($"DROP TABLE IF EXISTS dbo.{Typed}; IF EXISTS (SELECT 1 FROM sys.xml_schema_collections WHERE [name] = '{collection}') DROP XML SCHEMA COLLECTION dbo.{collection}");
        DropThem();
        Exec($"CREATE XML SCHEMA COLLECTION dbo.{collection} AS N'<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"a\" type=\"xs:string\"/></xs:schema>'");
        try
        {
            DeployTyped($"XML([dbo].[{collection}])", "N'<a>kept</a>'");
            WriteFile("Tables", $"dbo.{Typed}.json", TypedJson($"XML([dbo].[{collection}])").Replace("\"Nullable\": true", "\"Nullable\": false"));
            Deploy();
            Assert.Multiple(() =>
            {
                Assert.That(Scalar($"SELECT CONVERT(NVARCHAR(50), v) FROM dbo.{Typed}"), Is.EqualTo("<a>kept</a>"));
                Assert.That(Count($"SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{Typed}') AND [name] = 'v' AND is_nullable = 0"), Is.EqualTo(1), "the change was made");
            });
        }
        finally
        {
            DropThem();
        }
    }

    [TestCase("INT IDENTITY(1, 1)", "INT", "100")]
    [TestCase("int identity", "int", "100")]
    [TestCase("DECIMAL(9,0)IDENTITY(1,1) NOT FOR REPLICATION", "DECIMAL(9,0)", "101")]
    [TestCase("INT\tIDENTITY (1,1)", "INT", "100")]
    [TestCase("[dbo].[Row Identity] IDENTITY(1,1)", "[dbo].[Row Identity]", "100")]
    [TestCase("UNIQUEIDENTIFIER ROWGUIDCOL", "UNIQUEIDENTIFIER", "010")]
    [TestCase("dbo.IdentityCode", "dbo.IdentityCode", "000")]
    [TestCase("dbo.Identity", "dbo.Identity", "000")]
    [TestCase("[dbo].[Row Identity]", "[dbo].[Row Identity]", "000")]
    [TestCase("[dbo].[Row ROWGUIDCOL ]  ", "[dbo].[Row ROWGUIDCOL ]", "000")]
    [TestCase("XML(CONTENT IdentityDocs)", "XML(CONTENT IdentityDocs)", "000")]
    [TestCase("XML(DOCUMENT [dbo].[Identity])", "XML(DOCUMENT [dbo].[Identity])", "000")]
    [TestCase("NVARCHAR(30)", "NVARCHAR(30)", "000")]
    public void ADeclaredColumnOption_IsAWordAfterTheTypesName(string declared, string type, string options)
    {
        Assert.That(Scalar("SELECT RTRIM([TypeOnly]) + '|' + CONVERT(CHAR(1), [IsIdentity]) + CONVERT(CHAR(1), [IsRowGuidCol]) + CONVERT(CHAR(1), [IsNotForReplication]) " +
                           $"FROM SchemaSmith.fn_DeclaredColumnOptions(N'{declared}')")?.ToString(), Is.EqualTo($"{type}|{options}"));
    }

    // A rebuild copies into the new table with IDENTITY_INSERT on when a column is an identity, which this one is not.
    [Test]
    public void ARebuiltTable_WhoseColumnTypeNameHoldsTheWordIdentity_KeepsItsRows()
    {
        const string rebuilt = "dc_rebuilt_ident";
        static string Json(string vType) => $$"""
            { "Schema": "[dbo]", "Name": "[{{rebuilt}}]", "RebuildPolicy": { "Mode": "ALWAYS" },
              "Columns": [ { "Name": "[c]", "DataType": "[dbo].[dc Row Identity]", "Nullable": true }, { "Name": "[v]", "DataType": "{{vType}}", "Nullable": true } ] }
            """;
        Exec($"DROP TABLE IF EXISTS dbo.{rebuilt}; DROP TYPE IF EXISTS dbo.[dc Row Identity]; EXEC('CREATE TYPE dbo.[dc Row Identity] FROM INT')");
        try
        {
            WritePackage("");
            WriteFile("Tables", $"dbo.{rebuilt}.json", Json("INT"));
            Deploy();
            Exec($"INSERT dbo.{rebuilt} (c, v) VALUES (5, 7)");
            WriteFile("Tables", $"dbo.{rebuilt}.json", Json("BIGINT"));
            Deploy();
            Assert.That(Scalar($"SELECT CONVERT(VARCHAR(9), c) + '|' + CONVERT(VARCHAR(9), v) FROM dbo.{rebuilt}")?.ToString(), Is.EqualTo("5|7"));
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{rebuilt}; DROP TYPE IF EXISTS dbo.[dc Row Identity]");
        }
    }

    private void DeployComputedV(bool withRow = true)
    {
        Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        WritePackage("");
        WriteFile("Tables", $"dbo.{Typed}.json", TypedJson("INT", ", \"ComputedExpression\": \"[id]*(2)\""));
        Deploy();
        if (withRow) Exec($"INSERT dbo.{Typed} DEFAULT VALUES");
    }

    private static string PlainNotNullV(string extra = "") => TypedJson("INT", extra).Replace("\"Nullable\": true", "\"Nullable\": false");

    // #927: the column was dropped, the add failed (4901), and the table was left without it.
    [TestCase(false)]
    [TestCase(true)]
    public void AComputedColumnMadeNotNullWithoutADefault_IsRefusedWhileTheColumnIsStillThere(bool whatIf)
    {
        DeployComputedV();
        try
        {
            WriteFile("Tables", $"dbo.{Typed}.json", PlainNotNullV());
            var result = Deploy(whatIf: whatIf, expectSuccess: false);
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Does.Contain($"[dbo].[{Typed}].[v]").And.Contain("without a Default"), result.Failure?.Error);
                Assert.That(ValueOfV(), Is.EqualTo("2"), "the computed column is still there");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        }
    }

    // A rebuild copies the computed values into the new table, so nothing is dropped and added.
    [TestCase(false)]
    [TestCase(true)]
    public void AComputedColumnMadeNotNullWithoutADefault_OnATableThatIsRebuilt_KeepsItsValues(bool whatIf)
    {
        DeployComputedV();
        try
        {
            WriteFile("Tables", $"dbo.{Typed}.json", PlainNotNullV().Replace("\"Columns\"", "\"RebuildPolicy\": { \"Mode\": \"ALWAYS\" }, \"Columns\""));
            Deploy(whatIf: whatIf);
            Assert.Multiple(() =>
            {
                Assert.That(ValueOfV(), Is.EqualTo("2"));
                Assert.That(Count($"SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{Typed}') AND [name] = 'v' AND is_computed = 0"), Is.EqualTo(whatIf ? 0 : 1));
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        }
    }

    // The add fails on the row the server converts the default for, which nothing above it can foresee.
    [Test]
    public void AReplacedColumnWhoseAddFails_IsPutBack()
    {
        DeployComputedV();
        try
        {
            WriteFile("Tables", $"dbo.{Typed}.json", PlainNotNullV(", \"Default\": \"'x'\""));
            var result = Deploy(expectSuccess: false);
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Does.Contain("onversion failed"), result.Failure?.Error);
                Assert.That(ColumnExists(Typed, "v"), Is.True, "the old column is back");
                Assert.That(result.Audit.Where(r => r.Action == "dropped"), Is.Empty, "and the summary does not say it was dropped");
            });

            WriteFile("Tables", $"dbo.{Typed}.json", PlainNotNullV(", \"Default\": \"5\""));
            Deploy();
            Assert.That(ValueOfV(), Is.EqualTo("5"), "the corrected declaration deploys");
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        }
    }

    [Test]
    public void AComputedColumnMadeNotNullOnAnEmptyTable_IsReplaced()
    {
        DeployComputedV(withRow: false);
        try
        {
            WriteFile("Tables", $"dbo.{Typed}.json", PlainNotNullV());
            Deploy();
            Assert.That(Count($"SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{Typed}') AND [name] = 'v' AND is_computed = 0 AND is_nullable = 0"), Is.EqualTo(1));
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        }
    }

    // A table takes one identity, so the new one can be added only after the old one is dropped, in the same transaction.
    [Test]
    public void AColumnMadeTheIdentityWhileTheOldOneIsRemoved_IsReplaced()
    {
        static string Json(string columns) => $$"""{ "Schema": "[dbo]", "Name": "[{{Typed}}]", "Columns": [ {{columns}} ] }""";
        Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        try
        {
            WritePackage("");
            // k stays: SQL Server drops no table's last column.
            WriteFile("Tables", $"dbo.{Typed}.json", Json("""{ "Name": "[id]", "DataType": "INT IDENTITY(1, 1)", "Nullable": false }, { "Name": "[v]", "DataType": "INT", "Nullable": false }, { "Name": "[k]", "DataType": "INT", "Nullable": true }"""));
            Deploy();
            Exec($"INSERT dbo.{Typed} (v) VALUES (9)");
            WriteFile("Tables", $"dbo.{Typed}.json", Json("""{ "Name": "[v]", "DataType": "INT IDENTITY(1, 1)", "Nullable": false }, { "Name": "[k]", "DataType": "INT", "Nullable": true }"""));
            Deploy();
            Assert.That(Scalar($"SELECT name + '|' + CONVERT(CHAR(1), is_identity) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{Typed}') AND [name] <> 'k'")?.ToString(), Is.EqualTo("v|1"));
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.{Typed}");
        }
    }

    // The classifier itself, against what SQL Server was seen to do with data that does not fit (H3 P2, 2022).
    [TestCase("DECIMAL(18,4)", "DECIMAL(18,2)", "loses")]
    [TestCase("DECIMAL(18,2)", "DECIMAL(10,2)", "fails")]
    [TestCase("DECIMAL(18,2)", "DECIMAL(20,4)", "none")]
    [TestCase("DECIMAL(10,2)", "INT", "loses")]
    [TestCase("DATETIME2(7)", "DATETIME2(0)", "loses")]
    [TestCase("DATETIME2(7)", "DATETIME", "loses")]
    [TestCase("DATETIME", "DATE", "loses")]
    [TestCase("DATE", "DATETIME2", "none")]
    [TestCase("TIME(7)", "TIME(0)", "loses")]
    [TestCase("DATETIMEOFFSET", "DATETIME2", "loses")]
    [TestCase("FLOAT", "INT", "loses")]
    [TestCase("FLOAT", "REAL", "loses")]
    [TestCase("REAL", "FLOAT", "none")]
    [TestCase("INT", "BIGINT", "none")]
    [TestCase("BIGINT", "INT", "fails")]
    [TestCase("INT", "DECIMAL(10,2)", "fails")]
    [TestCase("BIGINT", "FLOAT", "loses")]
    [TestCase("INT", "VARCHAR(2)", "loses")]
    [TestCase("INT", "VARCHAR(20)", "none")]
    [TestCase("VARCHAR(10)", "VARCHAR(5)", "fails")]
    [TestCase("VARCHAR(10)", "INT", "fails")]
    [TestCase("VARCHAR(20)", "DECIMAL(10,2)", "loses")]
    [TestCase("VARCHAR(30)", "DATE", "loses")]
    [TestCase("VARCHAR(30)", "DATETIME2(0)", "loses")]
    [TestCase("VARCHAR(30)", "SMALLDATETIME", "loses")]
    [TestCase("VARCHAR(40)", "DATETIME2(7)", "fails")]
    [TestCase("VARCHAR(40)", "UNIQUEIDENTIFIER", "fails")]
    [TestCase("NVARCHAR(10)", "VARCHAR(10)", "loses")]
    [TestCase("VARCHAR(10)", "NVARCHAR(10)", "none")]
    [TestCase("VARCHAR(10)", "CHAR(10)", "none")]
    [TestCase("INT", "BIT", "loses")]
    [TestCase("MONEY", "INT", "loses")]
    [TestCase("VARBINARY(10)", "VARBINARY(2)", "fails")]
    [TestCase("VARCHAR(50)", "VARCHAR(MAX)", "none")]
    [TestCase("NVARCHAR(MAX)", "NVARCHAR(100)", "fails")]
    [TestCase("SYSNAME", "NVARCHAR(200)", "none")]
    [TestCase("INT", "INT IDENTITY(1, 1)", "none")]
    [TestCase("NVARCHAR(50)", "NVARCHAR(100) COLLATE Latin1_General_CI_AS", "none")]
    [TestCase("XML", "NVARCHAR(MAX)", "loses")]
    public void TheClassifierMatchesWhatTheEngineDoes(string from, string to, string expected)
    {
        Assert.That(Scalar($"SELECT SchemaSmith.fn_ColumnChangeLoss('{from}', '{to}')")?.ToString(), Is.EqualTo(expected));
    }
}
