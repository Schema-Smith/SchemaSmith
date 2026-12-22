// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A declared name with a letter the database's code page cannot hold is stored changed: '?' for a letter the page lacks,
/// a look-alike for one it maps (a dotless i becomes i). The deploy warns once per such name, naming what it becomes, and
/// changes nothing about what it deploys. A database whose code page holds every letter, or whose collation is UTF-8, is
/// not warned about.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
[TestFixture("Turkish_CI_AS", IngestEncoding.Json, "表", "Ω", "?", "?")]
[TestFixture("Turkish_CI_AS", IngestEncoding.Xml, "表", "Ω", "?", "?")]
[TestFixture("Latin1_General_CI_AS", IngestEncoding.Json, "ı", "ı", "i", "i")]
// A fullwidth letter is stored as its ASCII look-alike, which the collation, being width-insensitive, calls the same name.
[TestFixture("Latin1_General_CI_AS", IngestEncoding.Json, "Ａ", "Ａ", "A", "A")]
[TestFixture("Latin1_General_CI_AS", IngestEncoding.Json, "ü", "ü", null, null)]
[TestFixture("Latin1_General_100_CI_AS_SC_UTF8", IngestEncoding.Json, "表", "Ω", null, null)]
public class CodePageNameWarningTests(string collation, IngestEncoding encoding, string tableLetter, string columnLetter, string tableStored, string columnStored)
    : ObjectScriptDeployFixture
{
    private readonly string _database = "cpwarn_" + Guid.NewGuid().ToString("N")[..10];
    private string Table => "Tablo_" + tableLetter;
    private string Column => "Sutun_" + columnLetter;
    private bool Folds => tableStored != null;

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "Urun_" + tableLetter;

    protected override void BeforeConnecting()
    {
        if (collation.EndsWith("_UTF8", StringComparison.Ordinal) && MajorVersion() < 15)
            Assert.Ignore("a UTF-8 collation needs SQL Server 2019 or later");
        RunOnMaster($"CREATE DATABASE [{_database}] COLLATE {collation}");
        if (encoding == IngestEncoding.Xml) RunOnMaster($"ALTER DATABASE [{_database}] SET COMPATIBILITY_LEVEL = 120");
    }

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        Connection.Close();
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(command, _database);
    }

    private int MajorVersion()
    {
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS INT)";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private void RunOnMaster(string sql)
    {
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        command.ExecuteNonQuery();
    }

    [SetUp]
    public void ATableOfTheseNames()
    {
        // By the names the database stored, which are not the declared ones where the code page changed them.
        Exec("DECLARE @s NVARCHAR(MAX) = N''; SELECT @s += N'DROP TABLE [dbo].' + QUOTENAME(name) + N';' FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo'); EXEC (@s)");
        WritePackage("");
        WriteFile("Tables", "dbo.t.json", TableJson(Table, "PK_" + Table));
    }

    private string TableJson(string table, string key) => $$"""
        { "Schema": "[dbo]", "Name": "[{{table}}]",
          "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[{{Column}}]", "DataType": "INT", "Nullable": true } ],
          "Indexes": [ { "Name": "[{{key}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
        """;

    private static string Stored(string declared, string letter, string stored) => declared.Replace(letter, stored);

    private string[] Warnings(DeployResult result) => result.Log.Where(l => l != null && l.StartsWith("WARN") && l.Contains("in this database's code page")).ToArray();

    private void AssertWarnsOfEachName(DeployResult result)
    {
        var warnings = Warnings(result);
        if (!Folds)
        {
            Assert.That(warnings, Is.Empty, "every declared name survives this database's code page");
            return;
        }
        Assert.Multiple(() =>
        {
            foreach (var (declared, stored) in new[]
                     {
                         (Table, Stored(Table, tableLetter, tableStored)), (Column, Stored(Column, columnLetter, columnStored)),
                         ("PK_" + Table, Stored("PK_" + Table, tableLetter, tableStored)), (ProductName, Stored(ProductName, tableLetter, tableStored))
                     })
                Assert.That(warnings, Has.One.Contains($"Declared name '{declared}' is stored as '{stored}' in this database's code page."), $"{declared}: {string.Join(" | ", warnings)}");
            Assert.That(warnings, Has.Length.EqualTo(4), "one warning per name, and none for a name of ASCII letters");
        });
    }

    [Test]
    public void EachNameTheCodePageChanges_IsWarnedOf_AndTheDeployIsUnchanged()
    {
        var first = Deploy();
        var second = Deploy();

        AssertWarnsOfEachName(first);
        AssertWarnsOfEachName(second);
        Assert.Multiple(() =>
        {
            Assert.That(first.Log, Has.Some.Contains($"model ingest encoding: {encoding}"), "the deploy read the package on the path under test");
            Assert.That(Count("SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo')"), Is.EqualTo(1), "the one table, deployed as before");
            Assert.That(second.Audit, Is.Empty, $"the second deploy changed {second.DescribeAudit()}");
        });
    }

    // A check that cannot run never fails or changes the deploy: on this connection SQL Server reports an error as a message,
    // and the deploy would otherwise log it as an error of its own.
    [Test]
    public void ACheckThatCannotRun_IsSaidOnce_AndTheDeployGoesOnUnchanged()
    {
        var result = Deploy(configure: q => q.CodePageQuery = (_, names) => CodePageNames.Query("cpwarn_no_such_database", names));

        Assert.Multiple(() =>
        {
            Assert.That(result.Log.Where(l => l != null && (l.StartsWith("ERROR") || l.StartsWith(ErrorLogMark))), Is.Empty, "the failed check is not an error of the deploy");
            Assert.That(Warnings(result), Is.Empty);
            Assert.That(result.Log.Count(l => l != null && l.Contains("could not be checked")), Is.EqualTo(1), "the deploy says once that it could not check");
            Assert.That(Count("SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo')"), Is.EqualTo(1), "the table, deployed as without the check");
        });
    }

    [Test]
    public void AWhatIfRun_WarnsTheSame()
    {
        var whatIf = Deploy(whatIf: true);

        AssertWarnsOfEachName(whatIf);
        Assert.That(Count("SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo')"), Is.EqualTo(0), "a WhatIf run deploys nothing");
    }

    // Two names the code page stores alike: one line names both. The deploy itself is refused by the server, as before.
    [Test]
    public void NamesStoredAlike_ShareOneWarning()
    {
        if (tableStored != "?") Assert.Ignore("needs a code page that turns both letters into '?'");
        WriteFile("Tables", "dbo.t2.json", TableJson("Tablo_字", "PK_Tablo_字"));

        var result = Deploy(expectSuccess: false);

        Assert.That(Warnings(result), Has.One.Contains($"Declared names '{Table}' and 'Tablo_字' are both stored as 'Tablo_?' in this database's code page."),
            string.Join(" | ", Warnings(result)));
    }
}
