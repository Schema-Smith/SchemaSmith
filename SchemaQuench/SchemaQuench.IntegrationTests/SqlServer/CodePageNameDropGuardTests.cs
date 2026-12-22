// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A deploy reads the package's names through the database's code page, so a table or column whose stored name has a letter
/// that page cannot hold matches no declaration, whatever the package says. Dropping it for being absent from the package
/// would lose its rows or values; it is kept, with a warning naming it. Everything else removed from the package is dropped
/// as before: a name of ASCII letters, a name whose letters the code page holds, and, in a UTF-8 database, any name.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
[TestFixture("Latin1_General_CI_AS", true)]
[TestFixture("Latin1_General_100_CI_AS_SC_UTF8", false)]
public class CodePageNameDropGuardTests(string collation, bool folds) : ObjectScriptDeployFixture
{
    private const string Kept = "Δοκιμή";      // renamed in the database, then declared by that name
    private const string Undeclared = "Отчёт";  // renamed in the database, then left out of the package
    private const string Held = "Café";         // a letter the Latin1 code page holds
    private const string Ascii = "Gone";

    private readonly string _database = "cpguard_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "CodePageGuard";

    protected override void BeforeConnecting()
    {
        if (!folds && Convert.ToInt32(MasterScalar("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS INT)")) < 15)
            Assert.Ignore("a UTF-8 collation needs SQL Server 2019 or later");
        RunOnMaster($"CREATE DATABASE [{_database}] COLLATE {collation}");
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

    private void RunOnMaster(string sql)
    {
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        command.ExecuteNonQuery();
    }

    private object MasterScalar(string sql)
    {
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [SetUp]
    public void AnEmptyDatabase()
    {
        Exec("DECLARE @s NVARCHAR(MAX) = N''; SELECT @s += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(parent_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(name) + N';' FROM sys.foreign_keys; EXEC (@s)");
        Exec("DECLARE @s NVARCHAR(MAX) = N''; SELECT @s += N'DROP TABLE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N';' FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') OR SCHEMA_NAME(schema_id) IN (" + TestSchemaList + "); EXEC (@s)");
        Exec("DECLARE @s NVARCHAR(MAX) = N''; SELECT @s += N'DROP SCHEMA ' + QUOTENAME(name) + N';' FROM sys.schemas WHERE name IN (" + TestSchemaList + "); EXEC (@s)");
        WritePackage("");
    }

    private static string TableJson(string table, string key, params string[] columns) => $$"""
        { "Schema": "[dbo]", "Name": "[{{table}}]",
          "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }{{string.Concat(columns.Select(c => $$""", { "Name": "[{{c}}]", "DataType": "INT", "Nullable": true }"""))}} ],
          "Indexes": [ { "Name": "[{{key}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
        """;

    private bool TableExists(string name) => Count($"SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = N'{name}'") == 1;
    private long Rows(string name) => Count($"SELECT COUNT(*) FROM [dbo].[{name}]");
    private bool ColumnExists(string name) => Count($"SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Orders') AND name = N'{name}'") == 1;
    private static string[] KeptWarnings(DeployResult result, string kind) =>
        result.Log.Where(l => l != null && l.StartsWith("WARN") && l.Contains($"Kept {kind} ")).ToArray();

    private const string TableRefusal = "has a stored name with a letter this database's code page cannot hold. The package names it";

    // A table with a foreign key to the given one, declared as the package has it.
    private static string ChildJson(string related) => $$"""
        { "Schema": "[dbo]", "Name": "[Child]",
          "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[ParentId]", "DataType": "INT", "Nullable": true } ],
          "Indexes": [ { "Name": "[PK_Child]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ],
          "ForeignKeys": [ { "Name": "[FK_Child_P]", "Columns": "[ParentId]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{related}}]", "RelatedColumns": "[Id]" } ] }
        """;

    // The key does what it did: a row with no parent is refused, and so is deleting a parent row a child row needs.
    private void AssertTheForeignKeyStillHolds(string parent)
    {
        Assert.That(Count("SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.Child')"), Is.EqualTo(1), "the foreign key is there");
        Assert.That(Refuses("INSERT INTO [dbo].[Child] VALUES (9, 99)"), Is.EqualTo(547), "a child row with no parent is still refused");
        Assert.That(Refuses($"DELETE FROM [dbo].[{parent}] WHERE Id = 1"), Is.EqualTo(547), "a parent row a child row needs still cannot be deleted");
    }

    private static string[] TableRefusalLines(DeployResult result) => result.Log.Where(l => l != null && l.Contains(TableRefusal)).ToArray();
    private long TableCount() => Count("SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo')");
    private string FoldedName(string name) => Convert.ToString(Scalar($"SELECT CAST(CAST(N'{name}' AS VARCHAR(256)) AS NVARCHAR(256))"));

    // The state the product leaves when a table it deployed is renamed in the database to a name outside the code page.
    private void AnOwnedTableRenamed(string from, string to)
    {
        WriteFile("Tables", $"dbo.{from}.json", TableJson(from, "PK_" + from));
        WriteFile("Tables", "dbo.Child.json", ChildJson(from));
        Deploy(dropRemovedTables: true);
        Exec($"INSERT INTO [dbo].[{from}] (Id) VALUES (1), (2), (3); INSERT INTO [dbo].[Child] VALUES (1, 1)");
        Exec($"EXEC sp_rename N'dbo.{from}', N'{to}'");
    }

    // Its own package, extracted again, declares it whole under its stored name.
    [Test]
    public void AnOwnedTableDeclaredByItsStoredName_IsRefusedWhereTheCodePageCannotHoldIt_AndKeepsItsRows()
    {
        AnOwnedTableRenamed("Tbl", Kept);
        WritePackage("");
        WriteFile("Tables", "dbo.kept.json", TableJson(Kept, "PK_Tbl"));
        WriteFile("Tables", "dbo.Child.json", ChildJson(Kept));

        var whatIf = Deploy(dropRemovedTables: true, whatIf: true, expectSuccess: !folds);
        var deploy = Deploy(dropRemovedTables: true, expectSuccess: !folds);

        Assert.Multiple(() =>
        {
            Assert.That(TableExists(Kept), Is.True);
            Assert.That(Rows(Kept), Is.EqualTo(3), "the rows are there");
            Assert.That(TableCount(), Is.EqualTo(2), "no table was created beside it");
            AssertTheForeignKeyStillHolds(Kept);
            foreach (var run in new[] { whatIf, deploy })
                if (folds) Assert.That(TableRefusalLines(run), Has.Some.Contains($"[dbo].[{Kept}]"), "the refusal names the stored table");
                else Assert.That(TableRefusalLines(run), Is.Empty, "a UTF-8 database holds the name, so the table deploys");
        });
    }

    [Test]
    public void ATableTheProductNeverOwned_DeclaredByItsStoredName_IsRefusedTheSame()
    {
        Exec($"CREATE TABLE [dbo].[{Kept}] ([Id] INT NOT NULL CONSTRAINT [PK_Kept] PRIMARY KEY); INSERT INTO [dbo].[{Kept}] VALUES (1), (2), (3)");
        Exec($"CREATE TABLE [dbo].[Child] ([Id] INT NOT NULL CONSTRAINT [PK_Child] PRIMARY KEY, [ParentId] INT NULL CONSTRAINT [FK_Child_P] REFERENCES [dbo].[{Kept}] ([Id])); INSERT INTO [dbo].[Child] VALUES (1, 1)");
        WriteFile("Tables", "dbo.kept.json", TableJson(Kept, "PK_Kept"));
        WriteFile("Tables", "dbo.Child.json", ChildJson(Kept));

        var deploy = Deploy(expectSuccess: !folds);

        Assert.Multiple(() =>
        {
            Assert.That(Rows(Kept), Is.EqualTo(3), "the rows are there");
            Assert.That(TableCount(), Is.EqualTo(2), "no table was created beside it");
            AssertTheForeignKeyStillHolds(Kept);
            if (folds) Assert.That(TableRefusalLines(deploy), Has.Some.Contains($"[dbo].[{Kept}]"));
            else Assert.That(TableRefusalLines(deploy), Is.Empty);
        });
    }

    // A declared rename from the stored name: the old name arrives folded too, and cannot name the table to rename.
    [Test]
    public void ARenameFromAStoredNameTheCodePageCannotHold_IsRefused_AndTheTableStays()
    {
        Exec($"CREATE TABLE [dbo].[{Kept}] ([Id] INT NOT NULL CONSTRAINT [PK_Kept] PRIMARY KEY); INSERT INTO [dbo].[{Kept}] VALUES (1), (2), (3)");
        WriteFile("Tables", "dbo.Renamed.json", TableJson("Renamed", "PK_Kept").Replace("\"Name\": \"[Renamed]\"", $"\"Name\": \"[Renamed]\", \"OldName\": \"[{Kept}]\""));

        var deploy = Deploy(expectSuccess: !folds);

        Assert.Multiple(() =>
        {
            Assert.That(TableCount(), Is.EqualTo(1), "no table was created beside it");
            if (folds)
            {
                Assert.That(TableRefusalLines(deploy), Has.Some.Contains($"[dbo].[{Kept}]"));
                Assert.That(Rows(Kept), Is.EqualTo(3), "the table and its rows are there");
            }
            else Assert.That(Rows("Renamed"), Is.EqualTo(3), "a UTF-8 database renames it with its rows");
        });
    }

    // A database where an earlier deploy already created the empty table under the folded name beside the stored one.
    [Test]
    public void ATableBesideItsFoldedTwin_IsRefused_AndBothStay()
    {
        if (!folds) Assert.Ignore("needs a code page that folds the name");
        var twin = FoldedName(Kept);
        Exec($"CREATE TABLE [dbo].[{Kept}] ([Id] INT NOT NULL CONSTRAINT [PK_Kept] PRIMARY KEY); INSERT INTO [dbo].[{Kept}] VALUES (1), (2), (3)");
        Exec($"CREATE TABLE [dbo].[{twin}] ([Id] INT NOT NULL CONSTRAINT [PK_Twin] PRIMARY KEY)");
        WriteFile("Tables", "dbo.kept.json", TableJson(Kept, "PK_Kept"));

        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(TableRefusalLines(deploy), Has.Some.Contains($"[dbo].[{Kept}]"));
            Assert.That(Rows(Kept), Is.EqualTo(3), "the rows are there");
            Assert.That(TableCount(), Is.EqualTo(2), "both tables are there");
        });
    }

    // An owned table so named that the package no longer declares in any form: kept with a warning, while every other table
    // removed from the package is dropped as before.
    [Test]
    public void AnOwnedTableTheCodePageCannotHold_LeftOutOfThePackage_IsKeptWithItsRows_AndEveryOtherRemovedTableIsDropped()
    {
        foreach (var name in new[] { "Tbl2", Ascii, Held })
            WriteFile("Tables", $"dbo.{name}.json", TableJson(name, "PK_" + name));
        Deploy(dropRemovedTables: true);
        foreach (var name in new[] { "Tbl2", Ascii, Held })
            Exec($"INSERT INTO [dbo].[{name}] (Id) VALUES (1), (2), (3)");
        Exec($"EXEC sp_rename N'dbo.Tbl2', N'{Undeclared}'");
        WritePackage("");
        WriteFile("Tables", "dbo.Other.json", TableJson("Other", "PK_Other"));

        var whatIf = Deploy(dropRemovedTables: true, whatIf: true);
        var deploy = Deploy(dropRemovedTables: true);
        var again = Deploy(dropRemovedTables: true);

        Assert.Multiple(() =>
        {
            Assert.That(again.Audit, Is.Empty, $"the end state is stable; the second deploy changed {again.DescribeAudit()}");
            Assert.That(TableExists(Undeclared), Is.EqualTo(folds), folds ? $"{Undeclared} is kept: no declaration can name it" : $"{Undeclared} is dropped: a UTF-8 database holds its name");
            if (folds) Assert.That(Rows(Undeclared), Is.EqualTo(3), "and keeps its rows");
            Assert.That(TableExists(Ascii), Is.False, "a table of ASCII letters removed from the package is dropped");
            Assert.That(TableExists(Held), Is.False, "a table whose letters the code page holds is dropped when removed");
            foreach (var run in new[] { whatIf, deploy })
            {
                var kept = KeptWarnings(run, "table");
                if (folds) Assert.That(kept, Has.One.Contains($"[dbo].[{Undeclared}]"), string.Join(" | ", kept));
                else Assert.That(kept, Is.Empty, "a UTF-8 database keeps no table this way");
                if (folds) Assert.That(run.Log, Has.None.Contains($"Dropping table [dbo].[{Undeclared}]"));
                Assert.That(run.Log, Has.Some.Contains($"Dropping table [dbo].[{Ascii}]"), "the control is dropped, or listed as dropped by WhatIf");
            }
            var destructive = deploy.Log.Where(l => l != null && l.Contains("Destructive change: table")).ToArray();
            if (folds) Assert.That(destructive, Has.None.Contains(Undeclared), "a kept table is no destructive change");
            Assert.That(destructive, Has.Some.Contains(Ascii), "the dropped control is one");
        });
    }

    // The package no longer declares the table, but a table it declares still references it by its stored name.
    [Test]
    public void AnUndeclaredTableAForeignKeyStillReferences_IsRefused_AndTheKeyStillHolds()
    {
        if (!folds) Assert.Ignore("needs a code page that folds the name");
        AnOwnedTableRenamed("Tbl2", Undeclared);
        WritePackage("");
        WriteFile("Tables", "dbo.Child.json", ChildJson(Undeclared));

        var deploy = Deploy(dropRemovedTables: true, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(TableRefusalLines(deploy), Has.Some.Contains($"[dbo].[{Undeclared}]"));
            Assert.That(Rows(Undeclared), Is.EqualTo(3), "the rows are there");
            AssertTheForeignKeyStillHolds(Undeclared);
        });
    }

    // Left out of the package with a foreign key into it from a table the package does not declare either: kept, and the key
    // with it.
    [Test]
    public void AnUndeclaredTableKept_KeepsTheForeignKeysIntoIt()
    {
        if (!folds) Assert.Ignore("needs a code page that folds the name");
        WriteFile("Tables", "dbo.Tbl2.json", TableJson("Tbl2", "PK_Tbl2"));
        Deploy(dropRemovedTables: true);
        Exec("INSERT INTO [dbo].[Tbl2] (Id) VALUES (1), (2), (3)");
        Exec("CREATE TABLE [dbo].[Child] ([Id] INT NOT NULL CONSTRAINT [PK_Child] PRIMARY KEY, [ParentId] INT NULL CONSTRAINT [FK_Child_P] REFERENCES [dbo].[Tbl2] ([Id])); INSERT INTO [dbo].[Child] VALUES (1, 1)");
        Exec($"EXEC sp_rename N'dbo.Tbl2', N'{Undeclared}'");
        WritePackage("");
        WriteFile("Tables", "dbo.Other.json", TableJson("Other", "PK_Other"));

        var deploy = Deploy(dropRemovedTables: true);

        Assert.Multiple(() =>
        {
            Assert.That(KeptWarnings(deploy, "table"), Has.One.Contains($"[dbo].[{Undeclared}]"));
            Assert.That(Rows(Undeclared), Is.EqualTo(3), "the rows are there");
            AssertTheForeignKeyStillHolds(Undeclared);
        });
    }

    // A declared foreign key that references, on a table the package does not declare, a column whose stored name the code
    // page cannot hold.
    [Test]
    public void AForeignKeyToAColumnTheCodePageCannotHold_IsRefused_AndStillHolds()
    {
        if (!folds) Assert.Ignore("needs a code page that folds the name");
        Exec("CREATE TABLE [dbo].[P] ([Код] INT NOT NULL CONSTRAINT [PK_P] PRIMARY KEY); INSERT INTO [dbo].[P] VALUES (1), (2), (3)");
        Exec("CREATE TABLE [dbo].[Child] ([Id] INT NOT NULL CONSTRAINT [PK_Child] PRIMARY KEY, [ParentId] INT NULL CONSTRAINT [FK_Child_P] REFERENCES [dbo].[P] ([Код])); INSERT INTO [dbo].[Child] VALUES (1, 1)");
        WriteFile("Tables", "dbo.Child.json", ChildJson("P").Replace("\"RelatedColumns\": \"[Id]\"", "\"RelatedColumns\": \"[Код]\""));

        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(RefusalLines(deploy), Has.Some.Contains("[dbo].[P]").And.Contains("[Код]"));
            Assert.That(Count("SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.Child')"), Is.EqualTo(1), "the foreign key is there");
            Assert.That(Refuses("INSERT INTO [dbo].[Child] VALUES (9, 99)"), Is.EqualTo(547), "a child row with no parent is still refused");
        });
    }

    [Test]
    public void AnUndeclaredTableTheProductNeverOwned_AForeignKeyReferences_IsRefusedTheSame()
    {
        if (!folds) Assert.Ignore("needs a code page that folds the name");
        Exec($"CREATE TABLE [dbo].[{Undeclared}] ([Id] INT NOT NULL CONSTRAINT [PK_U] PRIMARY KEY); INSERT INTO [dbo].[{Undeclared}] VALUES (1), (2), (3)");
        Exec($"CREATE TABLE [dbo].[Child] ([Id] INT NOT NULL CONSTRAINT [PK_Child] PRIMARY KEY, [ParentId] INT NULL CONSTRAINT [FK_Child_P] REFERENCES [dbo].[{Undeclared}] ([Id])); INSERT INTO [dbo].[Child] VALUES (1, 1)");
        WriteFile("Tables", "dbo.Child.json", ChildJson(Undeclared));

        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(TableRefusalLines(deploy), Has.Some.Contains($"[dbo].[{Undeclared}]"));
            Assert.That(Rows(Undeclared), Is.EqualTo(3), "the rows are there");
            AssertTheForeignKeyStillHolds(Undeclared);
        });
    }

    // A database where the declared names were only ever stored folded, by earlier deploys: it deploys as before, warned of.
    [Test]
    public void NamesOnlyEverStoredFolded_DeployAsBefore()
    {
        WriteFile("Tables", "dbo.kept.json", TableJson(Kept, "PK_Kept", "Имя"));
        Deploy();
        var stored = Convert.ToString(Scalar("SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo')"));
        Exec($"INSERT INTO [dbo].[{stored}] (Id) VALUES (1), (2), (3)");

        var second = Deploy();
        var third = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(stored, Is.EqualTo(folds ? FoldedName(Kept) : Kept));
            Assert.That(Rows(stored), Is.EqualTo(3), "the rows are there");
            Assert.That(TableRefusalLines(second).Concat(RefusalLines(second)), Is.Empty, "not refused");
            Assert.That(third.Audit, Is.Empty, $"stable; the third deploy changed {third.DescribeAudit()}");
        });
    }

    private const string Refusal = "holds columns whose stored names have a letter this database's code page cannot hold";

    // What a table needs from its column: a key, a unique constraint, a default, a check and a foreign key, each named in ASCII.
    private void ATableWithRulesOnAColumn(string column, bool unique = true)
    {
        Exec("CREATE TABLE [dbo].[Parent] ([Id] INT NOT NULL CONSTRAINT [PK_Parent] PRIMARY KEY)");
        Exec("INSERT INTO [dbo].[Parent] VALUES (10), (20), (30)");
        Exec($"CREATE TABLE [dbo].[T] ([Id] INT NOT NULL CONSTRAINT [PK_T] PRIMARY KEY, [{column}] INT NULL CONSTRAINT [DF_T_C] DEFAULT (10), " +
             (unique ? $"CONSTRAINT [UQ_T_C] UNIQUE ([{column}]), " : "") + $"CONSTRAINT [CK_T_C] CHECK ([{column}] > (0)), " +
             $"CONSTRAINT [FK_T_C] FOREIGN KEY ([{column}]) REFERENCES [dbo].[Parent] ([Id]))");
        Exec($"CREATE INDEX [IX_T_C] ON [dbo].[T] ([{column}])");
        Exec("INSERT INTO [dbo].[T] VALUES (1, 10), (2, 20), (3, 30)");
        WriteFile("Tables", "dbo.Parent.json", """
            { "Schema": "[dbo]", "Name": "[Parent]", "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_Parent]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
            """);
        WriteFile("Tables", "dbo.T.json", $$"""
            { "Schema": "[dbo]", "Name": "[T]",
              "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[{{column}}]", "DataType": "INT", "Nullable": true, "Default": "(10)" } ],
              "Indexes": [ { "Name": "[PK_T]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" },
                           {{(unique ? $$"""{ "Name": "[UQ_T_C]", "Unique": true, "UniqueConstraint": true, "IndexColumns": "[{{column}}]" },""" : "")}}
                           { "Name": "[IX_T_C]", "IndexColumns": "[{{column}}]" } ],
              "CheckConstraints": [ { "Name": "[CK_T_C]", "Expression": "[{{column}}]>(0)" } ],
              "ForeignKeys": [ { "Name": "[FK_T_C]", "Columns": "[{{column}}]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[Parent]", "RelatedColumns": "[Id]" } ] }
            """);
    }

    // The error number the server answers an insert with, or null when it takes the row.
    private int? Refuses(string sql)
    {
        try { Exec(sql); return null; }
        catch (Microsoft.Data.SqlClient.SqlException e) { return e.Number; }
    }

    // The rules, by what they do: each row they forbid is still refused through the column, and the values are there.
    private void AssertTheRulesStillHold(string column, bool unique = true)
    {
        Assert.That(Count($"SELECT SUM([{column}]) FROM [dbo].[T]"), Is.EqualTo(60), "the values are there");
        if (unique) Assert.That(Refuses($"INSERT INTO [dbo].[T] ([Id], [{column}]) VALUES (4, 10)"), Is.EqualTo(2627), "a duplicate is still refused");
        Assert.That(Refuses($"INSERT INTO [dbo].[T] ([Id], [{column}]) VALUES (5, -1)"), Is.EqualTo(547), "a value the check forbids is still refused");
        Assert.That(Refuses($"INSERT INTO [dbo].[T] ([Id], [{column}]) VALUES (6, 99)"), Is.EqualTo(547), "a row with no parent is still refused");
        Assert.That(Count("SELECT COUNT(*) FROM [dbo].[T]"), Is.EqualTo(3), "nothing got in");
    }

    private static string[] RefusalLines(DeployResult result) => result.Log.Where(l => l != null && l.Contains(Refusal)).ToArray();

    [TestCase(true)]
    [TestCase(false)]
    public void ADeclaredTableWithAColumnTheCodePageCannotHold_IsRefusedBeforeAnyChange_AndItsRulesStillHold(bool unique)
    {
        ATableWithRulesOnAColumn("Имя", unique);

        var whatIf = Deploy(whatIf: true, expectSuccess: !folds);
        var deploy = Deploy(expectSuccess: !folds);
        var again = Deploy(expectSuccess: !folds);

        Assert.Multiple(() =>
        {
            AssertTheRulesStillHold("Имя", unique);
            Assert.That(Count("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.T')"), Is.EqualTo(2), "no column was added beside it");
            foreach (var run in new[] { whatIf, deploy, again })
                if (folds) Assert.That(RefusalLines(run), Has.Some.Contains("[dbo].[T]").And.Contains("[Имя]"), "the refusal names the table and the column");
                else Assert.That(RefusalLines(run), Is.Empty, "a UTF-8 database holds the name, so the table deploys");
            if (!folds) Assert.That(again.Audit, Is.Empty, $"a UTF-8 database deploys it unchanged; the third deploy changed {again.DescribeAudit()}");
        });
    }

    // With table updates off only the indexes are deployed, and they are refused the same way.
    [Test]
    public void TheSameTable_IsRefusedWhenOnlyItsIndexesAreDeployed()
    {
        if (!folds) Assert.Ignore("a UTF-8 database is not refused");
        WritePackageWith(", \"IndexOnlyTableQuenches\": true", "");
        ATableWithRulesOnAColumn("Имя");

        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            AssertTheRulesStillHold("Имя");
            Assert.That(RefusalLines(deploy), Has.Some.Contains("[dbo].[T]").And.Contains("[Имя]"));
        });
    }

    // A table that already holds the column and the one an earlier deploy added under the name the code page gives it.
    [Test]
    public void ATableHoldingTheColumnAndItsFoldedTwin_IsRefused_AndKeepsBoth()
    {
        if (!folds) Assert.Ignore("needs a code page that folds the name");
        Exec("CREATE TABLE [dbo].[T] ([Id] INT NOT NULL CONSTRAINT [PK_T] PRIMARY KEY, [Имя] INT NULL, [???] INT NULL)");
        Exec("INSERT INTO [dbo].[T] VALUES (1, 10, NULL), (2, 20, NULL), (3, 30, NULL)");
        WriteFile("Tables", "dbo.T.json", TableJson("T", "PK_T", "Имя", "???"));

        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(RefusalLines(deploy), Has.Some.Contains("[dbo].[T]").And.Contains("[Имя]"));
            Assert.That(Count("SELECT SUM([Имя]) FROM [dbo].[T]"), Is.EqualTo(60), "the values are there");
            Assert.That(Count("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.T')"), Is.EqualTo(3), "both columns are there");
        });
    }

    // A declared column rename from the stored name: the old name arrives folded too, and cannot name the column to rename.
    [Test]
    public void AColumnRenameFromAStoredNameTheCodePageCannotHold_IsRefused_AndKeepsTheValues()
    {
        Exec("CREATE TABLE [dbo].[T] ([Id] INT NOT NULL CONSTRAINT [PK_T] PRIMARY KEY, [Имя] INT NULL); INSERT INTO [dbo].[T] VALUES (1, 10), (2, 20), (3, 30)");
        WriteFile("Tables", "dbo.T.json", TableJson("T", "PK_T", "Name").Replace("{ \"Name\": \"[Name]\",", "{ \"Name\": \"[Name]\", \"OldName\": \"[Имя]\","));

        var deploy = Deploy(expectSuccess: !folds);

        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.T')"), Is.EqualTo(2), "no column was added beside it");
            if (folds)
            {
                Assert.That(RefusalLines(deploy), Has.Some.Contains("[dbo].[T]").And.Contains("[Имя]"));
                Assert.That(Count("SELECT SUM([Имя]) FROM [dbo].[T]"), Is.EqualTo(60), "the values are there");
            }
            else Assert.That(Count("SELECT SUM([Name]) FROM [dbo].[T]"), Is.EqualTo(60), "a UTF-8 database renames it with its values");
        });
    }

    // A letter outside the Basic Multilingual Plane is two UTF-16 units and becomes two '?': compared as bytes, the stored name
    // and the name the code page gives it still differ, so the column and the table are refused as the others are.
    [Test]
    public void ASupplementaryLetterInAColumnOrTableName_IsRefusedTheSame()
    {
        const string column = "𝔸";
        const string table = "Tab𝔹";
        Exec($"CREATE TABLE [dbo].[T] ([Id] INT NOT NULL CONSTRAINT [PK_T] PRIMARY KEY, [{column}] INT NULL); INSERT INTO [dbo].[T] VALUES (1, 10), (2, 20), (3, 30)");
        WriteFile("Tables", "dbo.T.json", TableJson("T", "PK_T", column));
        var columnRun = Deploy(expectSuccess: !folds);

        Assert.Multiple(() =>
        {
            Assert.That(Count($"SELECT SUM([{column}]) FROM [dbo].[T]"), Is.EqualTo(60), "the values are there");
            Assert.That(Count("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.T')"), Is.EqualTo(2), "no column was added beside it");
            if (folds) Assert.That(RefusalLines(columnRun), Has.Some.Contains("[dbo].[T]").And.Contains($"[{column}]"));
            else Assert.That(RefusalLines(columnRun), Is.Empty);
        });

        Exec("DROP TABLE [dbo].[T]");
        Exec($"CREATE TABLE [dbo].[{table}] ([Id] INT NOT NULL CONSTRAINT [PK_S] PRIMARY KEY); INSERT INTO [dbo].[{table}] VALUES (1), (2), (3)");
        WritePackage("");
        WriteFile("Tables", "dbo.s.json", TableJson(table, "PK_S"));
        var tableRun = Deploy(expectSuccess: !folds);

        Assert.Multiple(() =>
        {
            Assert.That(Rows(table), Is.EqualTo(3), "the rows are there");
            Assert.That(TableCount(), Is.EqualTo(1), "no table was created beside it");
            if (folds) Assert.That(TableRefusalLines(tableRun), Has.Some.Contains($"[dbo].[{table}]"));
            else Assert.That(TableRefusalLines(tableRun), Is.Empty);
        });
    }

    private const string Cyrillic = "Схема";
    private const string SchemaRefusal = "has a stored name with a letter this database's code page cannot hold. The package names it, but the name reaches the server as";
    private static readonly string TestSchemaList = string.Join(", ", new[] { Cyrillic, "?????", "Cena", "Čena" }.Select(n => $"N'{n}'"));

    private static string[] SchemaRefusalLines(DeployResult result) =>
        result.Log.Where(l => l != null && l.Contains("Schema [") && l.Contains(SchemaRefusal)).ToArray();

    private static string InSchema(string json, string schema) => json.Replace("\"Schema\": \"[dbo]\"", $"\"Schema\": \"[{schema}]\"");
    private static string ChildJsonTo(string schema, string table) => ChildJson(table).Replace("\"RelatedTableSchema\": \"[dbo]\"", $"\"RelatedTableSchema\": \"[{schema}]\"");
    private long TablesIn(string schema) => Count($"SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID(N'{schema}')");

    // A table in a schema the code page cannot hold, with rows, and a table in dbo whose foreign key references it.
    private void AnItemInASchema(string schema, bool owned = false)
    {
        Exec($"CREATE SCHEMA [{schema}]");
        Exec($"CREATE TABLE [{schema}].[Item] ([Id] INT NOT NULL CONSTRAINT [PK_Item] PRIMARY KEY); INSERT INTO [{schema}].[Item] VALUES (1), (2), (3)");
        Exec($"CREATE TABLE [dbo].[Child] ([Id] INT NOT NULL CONSTRAINT [PK_Child] PRIMARY KEY, [ParentId] INT NULL CONSTRAINT [FK_Child_P] REFERENCES [{schema}].[Item] ([Id])); INSERT INTO [dbo].[Child] VALUES (1, 1)");
        if (owned) Exec($"EXEC sp_addextendedproperty N'ProductName', N'{ProductName}', N'SCHEMA', N'{schema}', N'TABLE', N'Item'");
    }

    private void AssertTheItemAndItsKeyStay(string schema)
    {
        Assert.That(Count($"SELECT COUNT(*) FROM [{schema}].[Item]"), Is.EqualTo(3), "the rows are there");
        Assert.That(Count("SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.Child')"), Is.EqualTo(1), "the foreign key is there");
        Assert.That(Refuses("INSERT INTO [dbo].[Child] VALUES (9, 99)"), Is.EqualTo(547), "a child row with no parent is still refused");
        Assert.That(Refuses($"DELETE FROM [{schema}].[Item] WHERE Id = 1"), Is.EqualTo(547), "a parent row a child row needs still cannot be deleted");
    }

    // The schema of the folded name exists beside the stored one, so the deploy would make the table again there.
    [TestCase(true)]
    [TestCase(false)]
    public void ATableInASchemaTheCodePageCannotHold_IsRefused_AndTheKeyIntoItStillHolds(bool foldedSchemaExists)
    {
        if (!folds && !foldedSchemaExists) Assert.Ignore("covered by the other case");
        AnItemInASchema(Cyrillic);
        if (foldedSchemaExists) Exec("CREATE SCHEMA [?????]");
        WriteFile("Tables", "s.Item.json", InSchema(TableJson("Item", "PK_Item"), Cyrillic));
        WriteFile("Tables", "dbo.Child.json", ChildJsonTo(Cyrillic, "Item"));

        var deploy = Deploy(expectSuccess: !folds);

        Assert.Multiple(() =>
        {
            AssertTheItemAndItsKeyStay(Cyrillic);
            if (foldedSchemaExists) Assert.That(TablesIn("?????"), Is.EqualTo(0), "no table was made in the schema of the folded name");
            if (folds) Assert.That(SchemaRefusalLines(deploy), Has.Some.Contains($"[{Cyrillic}]"));
            else Assert.That(SchemaRefusalLines(deploy), Is.Empty, "a UTF-8 database holds the name, so the table deploys");
        });
    }

    // The package names the table only as the one a foreign key references, as an earlier SchemaTongs wrote it, and no schema
    // of the folded name exists: nothing tries to create the table, so only the refusal keeps the key.
    [Test]
    public void ATableInSuchASchemaNamedOnlyByAForeignKey_IsRefused_AndTheKeyStillHolds()
    {
        if (!folds) Assert.Ignore("needs a code page that folds the name");
        AnItemInASchema(Cyrillic, owned: true);
        WriteFile("Tables", "dbo.Child.json", ChildJsonTo(Cyrillic, "Item"));

        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            AssertTheItemAndItsKeyStay(Cyrillic);
            Assert.That(SchemaRefusalLines(deploy), Has.Some.Contains($"[{Cyrillic}]"));
        });
    }

    // A schema of the folded name made by earlier deploys, and no schema of the real name: deploys into it as before.
    [Test]
    public void ASchemaOnlyEverStoredFolded_DeploysAsBefore()
    {
        if (!folds) Assert.Ignore("needs a code page that folds the name");
        Exec("CREATE SCHEMA [?????]");
        WriteFile("Tables", "s.Item.json", InSchema(TableJson("Item", "PK_Item"), Cyrillic));
        Deploy();
        Exec("INSERT INTO [?????].[Item] VALUES (1), (2), (3)");

        var second = Deploy();
        var third = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT COUNT(*) FROM [?????].[Item]"), Is.EqualTo(3), "the rows are there");
            Assert.That(SchemaRefusalLines(second), Is.Empty, "not refused");
            Assert.That(third.Audit, Is.Empty, $"stable; the third deploy changed {third.DescribeAudit()}");
        });
    }

    // An owned table in such a schema that the package no longer names, nor its schema: the tables dropped for leaving the
    // product are looked for only in the schemas the package declares, so it stays with its rows.
    [Test]
    public void AnOwnedTableInSuchASchema_LeftOutOfThePackage_IsKeptWithItsRows()
    {
        AnItemInASchema(Cyrillic, owned: true);
        Exec("ALTER TABLE [dbo].[Child] DROP CONSTRAINT [FK_Child_P]; DROP TABLE [dbo].[Child]");
        if (folds) Exec("CREATE SCHEMA [?????]");
        WriteFile("Tables", "dbo.Other.json", TableJson("Other", "PK_Other"));

        Deploy(dropRemovedTables: true);

        Assert.That(Count($"SELECT COUNT(*) FROM [{Cyrillic}].[Item]"), Is.EqualTo(3), "the table and its rows are there");
    }

    // A schema whose name the code page turns into a declared schema's name: refused where it holds the declared table, and
    // left alone where it holds only tables the package does not name.
    [TestCase(true)]
    [TestCase(false)]
    public void ALookAlikeSchema_IsRefusedOnlyWhereItHoldsADeclaredTable(bool holdsTheDeclaredTable)
    {
        if (!folds) Assert.Ignore("needs a code page that folds the name");
        Exec("CREATE SCHEMA [Cena]");
        Exec("CREATE TABLE [Cena].[Item] ([Id] INT NOT NULL CONSTRAINT [PK_Item] PRIMARY KEY); INSERT INTO [Cena].[Item] VALUES (1), (2), (3)");
        Exec("CREATE SCHEMA [Čena]");
        var neighbour = holdsTheDeclaredTable ? "Item" : "Ledger";
        Exec($"CREATE TABLE [Čena].[{neighbour}] ([Id] INT NOT NULL CONSTRAINT [PK_N] PRIMARY KEY); INSERT INTO [Čena].[{neighbour}] VALUES (1), (2), (3)");
        WriteFile("Tables", "c.Item.json", InSchema(TableJson("Item", "PK_Item"), "Cena"));

        var deploy = Deploy(expectSuccess: !holdsTheDeclaredTable);

        Assert.Multiple(() =>
        {
            Assert.That(Count($"SELECT COUNT(*) FROM [Čena].[{neighbour}]"), Is.EqualTo(3), "the neighbour's rows are there");
            Assert.That(TablesIn("Čena"), Is.EqualTo(1), "nothing was made in the neighbour");
            Assert.That(Count("SELECT COUNT(*) FROM [Cena].[Item]"), Is.EqualTo(3));
            if (holdsTheDeclaredTable) Assert.That(SchemaRefusalLines(deploy), Has.Some.Contains("[Čena]"));
            else Assert.That(SchemaRefusalLines(deploy), Is.Empty, "a neighbour holding no declared table is left alone");
        });
    }

    private const string AlikeRefusal = "that reach the server under the same name";
    private static string[] AlikeLines(DeployResult result) => result.Log.Where(l => l != null && l.Contains(AlikeRefusal)).ToArray();

    // A table whose rules are named as given: an index and a check on each of a and b, a unique constraint and a foreign key on c.
    private void ATableWithNamedRules(string ixA, string ixB, string ckA, string ckB, bool indexes = true)
    {
        Exec("CREATE TABLE [dbo].[Parent] ([Id] INT NOT NULL CONSTRAINT [PK_Parent] PRIMARY KEY); INSERT INTO [dbo].[Parent] VALUES (10), (20), (30)");
        Exec($"CREATE TABLE [dbo].[T] ([Id] INT NOT NULL CONSTRAINT [PK_T] PRIMARY KEY, [a] INT NULL, [b] INT NULL, [c] INT NULL, " +
             $"CONSTRAINT [{ckA}] CHECK ([a] > (0)), CONSTRAINT [{ckB}] CHECK ([b] > (0)), CONSTRAINT [UQ_T_c] UNIQUE ([c]), " +
             $"CONSTRAINT [FK_T_c] FOREIGN KEY ([c]) REFERENCES [dbo].[Parent] ([Id]))");
        if (indexes) Exec($"CREATE INDEX [{ixA}] ON [dbo].[T] ([a]); CREATE INDEX [{ixB}] ON [dbo].[T] ([b])");
        Exec("INSERT INTO [dbo].[T] VALUES (1, 1, 1, 10), (2, 2, 2, 20), (3, 3, 3, 30)");
        var ix = indexes ? $$""", { "Name": "[{{ixA}}]", "IndexColumns": "[a]" }, { "Name": "[{{ixB}}]", "IndexColumns": "[b]" }""" : "";
        WriteFile("Tables", "dbo.Parent.json", """
            { "Schema": "[dbo]", "Name": "[Parent]", "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_Parent]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
            """);
        WriteFile("Tables", "dbo.T.json", $$"""
            { "Schema": "[dbo]", "Name": "[T]",
              "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[a]", "DataType": "INT", "Nullable": true },
                           { "Name": "[b]", "DataType": "INT", "Nullable": true }, { "Name": "[c]", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "[PK_T]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" },
                           { "Name": "[UQ_T_c]", "Unique": true, "UniqueConstraint": true, "IndexColumns": "[c]" }{{ix}} ],
              "CheckConstraints": [ { "Name": "[{{ckA}}]", "Expression": "[a]>(0)" }, { "Name": "[{{ckB}}]", "Expression": "[b]>(0)" } ],
              "ForeignKeys": [ { "Name": "[FK_T_c]", "Columns": "[c]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[Parent]", "RelatedColumns": "[Id]" } ] }
            """);
    }

    private void AssertTheNamedRulesStillHold()
    {
        Assert.That(Refuses("INSERT INTO [dbo].[T] VALUES (4, -1, 1, NULL)"), Is.EqualTo(547), "a value the check on a forbids is still refused");
        Assert.That(Refuses("INSERT INTO [dbo].[T] VALUES (5, 1, -1, NULL)"), Is.EqualTo(547), "a value the check on b forbids is still refused");
        Assert.That(Refuses("INSERT INTO [dbo].[T] VALUES (6, 1, 1, 99)"), Is.EqualTo(547), "a row with no parent is still refused");
        Assert.That(Refuses("INSERT INTO [dbo].[T] VALUES (7, 1, 1, 10)"), Is.EqualTo(2627), "a duplicate is still refused");
        Assert.That(Count("SELECT COUNT(*) FROM [dbo].[T]"), Is.EqualTo(3), "nothing got in");
    }

    // Rule names whose letters the code page turns into the same text, or a look-alike beside the plain name.
    [TestCase("IX_Аб", "IX_Бв", "CK_Аб", "CK_Бв", true, TestName = "TwoIndexesAndTwoChecksArrivingAlike_AreRefused_AndTheRulesHold")]
    [TestCase("", "", "CK_Аб", "CK_Бв", false, TestName = "TwoChecksArrivingAlike_AreRefused_AndTheRulesHold")]
    [TestCase("IX_Čena", "IX_Cena", "CK_Čena", "CK_Cena", true, TestName = "ALookAlikeRuleNameBesideThePlainOne_IsRefused_AndTheRulesHold")]
    public void RuleNamesArrivingAlike(string ixA, string ixB, string ckA, string ckB, bool indexes)
    {
        ATableWithNamedRules(ixA, ixB, ckA, ckB, indexes);
        var before = Count("SELECT CHECKSUM_AGG(CHECKSUM(name)) FROM sys.objects WHERE parent_object_id = OBJECT_ID(N'dbo.T')") + Count("SELECT ISNULL(CHECKSUM_AGG(CHECKSUM(name)), 0) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.T')");

        var deploy = Deploy(expectSuccess: !folds);
        var again = Deploy(expectSuccess: !folds);

        Assert.Multiple(() =>
        {
            AssertTheNamedRulesStillHold();
            if (folds)
            {
                Assert.That(AlikeLines(deploy), Has.Some.Contains("[dbo].[T]").Or.Contains("[dbo]"), "the refusal names where the names meet");
                var after = Count("SELECT CHECKSUM_AGG(CHECKSUM(name)) FROM sys.objects WHERE parent_object_id = OBJECT_ID(N'dbo.T')") + Count("SELECT ISNULL(CHECKSUM_AGG(CHECKSUM(name)), 0) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.T')");
                Assert.That(after, Is.EqualTo(before), "nothing was renamed, dropped or added");
            }
            else Assert.That(again.Audit, Is.Empty, $"a UTF-8 database deploys them; the second deploy changed {again.DescribeAudit()}");
        });
    }

    [Test]
    public void TwoIndexesArrivingAlike_AreRefusedWhenOnlyIndexesAreDeployed()
    {
        if (!folds) Assert.Ignore("needs a code page that folds the name");
        WritePackageWith(", \"IndexOnlyTableQuenches\": true", "");
        ATableWithNamedRules("IX_Аб", "IX_Бв", "CK_a", "CK_b");

        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(AlikeLines(deploy), Has.Some.Contains("[dbo].[T]"));
            Assert.That(Count("SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.T') AND name IN (N'IX_Аб', N'IX_Бв')"), Is.EqualTo(2), "both indexes keep their names");
            AssertTheNamedRulesStillHold();
        });
    }

    // Names whose letters the code page cannot hold but that arrive different from each other deploy as before.
    [Test]
    public void RuleNamesArrivingDifferent_DeployAsBefore()
    {
        ATableWithNamedRules("IX_А", "IX_Бв", "CK_А", "CK_Бв");

        Deploy();
        var again = Deploy();

        Assert.Multiple(() =>
        {
            AssertTheNamedRulesStillHold();
            Assert.That(AlikeLines(again), Is.Empty);
            Assert.That(again.Audit, Is.Empty, $"stable; the second deploy changed {again.DescribeAudit()}");
        });
    }

    // Constraint names are one namespace for a whole schema; index names only for their own table.
    [TestCase(true, TestName = "TwoChecksOnDifferentTablesArrivingAlike_AreRefused")]
    [TestCase(false, TestName = "TwoIndexesOnDifferentTablesArrivingAlike_Deploy")]
    public void NamesArrivingAlikeOnDifferentTables(bool checks)
    {
        string Json(string table, string name) => checks
            ? TableJson(table, "PK_" + table, "a").Replace("\"Indexes\":", $"\"CheckConstraints\": [ {{ \"Name\": \"[{name}]\", \"Expression\": \"[a]>(0)\" }} ], \"Indexes\":")
            : TableJson(table, "PK_" + table, "a").Replace("\"IndexColumns\": \"[Id]\" }", $"\"IndexColumns\": \"[Id]\" }}, {{ \"Name\": \"[{name}]\", \"IndexColumns\": \"[a]\" }}");
        WriteFile("Tables", "dbo.T1.json", Json("T1", "X_Аб"));
        WriteFile("Tables", "dbo.T2.json", Json("T2", "X_Бв"));

        var deploy = Deploy(expectSuccess: !(checks && folds));

        if (checks && folds) Assert.That(AlikeLines(deploy), Has.Some.Contains("[dbo]"));
        else Assert.That(AlikeLines(deploy), Is.Empty);
    }

    // The refusal is only for a stored name the package still declares, folded. A column removed from the package is dropped
    // as before, whatever its letters.
    [Test]
    public void ColumnsRemovedFromThePackage_AreDroppedAsBefore()
    {
        var removed = new[] { Ascii, "Größe", Undeclared };
        Exec($"CREATE TABLE [dbo].[Orders] ([Id] INT NOT NULL CONSTRAINT [PK_Orders] PRIMARY KEY, [Note] INT NULL{string.Concat(removed.Select(c => $", [{c}] INT NULL"))})");
        Exec($"INSERT INTO [dbo].[Orders] ([Id], [Note]) VALUES (1, 1), (2, 2), (3, 3)");
        WriteFile("Tables", "dbo.Orders.json", TableJson("Orders", "PK_Orders", "Note"));

        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            foreach (var column in removed) Assert.That(ColumnExists(column), Is.False, $"{column}, removed from the package, is dropped");
            Assert.That(RefusalLines(deploy), Is.Empty);
        });
    }
}
