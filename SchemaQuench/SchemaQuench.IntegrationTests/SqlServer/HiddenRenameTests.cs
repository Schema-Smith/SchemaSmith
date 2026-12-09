// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A declared rename (OldName) deployed by an account the old table is hidden from. OBJECT_ID reads a hidden table as
/// absent, so the rename was never planned: the new name was created empty, the deploy exited 0, and the data stayed in a
/// table the package no longer declared. The refusal reads the old table by its declared name, so each case also runs
/// with a schema and an old name holding a closing bracket, a quote, a dot and a space.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class HiddenRenameTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "HiddenRename";

    private const string Login = "ss_hidden_rename";
    private const string PlainSchema = "dbo";
    private const string HostileSchema = "h r]'.s";
    private const string PlainOld = "hr_client";
    private const string HostileOld = "o]l'd. n";
    private const string ViewOld = "hr_client_v";
    private readonly string _password = "Hr!" + Guid.NewGuid().ToString("N")[..20];

    private static string Q(string name) => "[" + name.Replace("]", "]]") + "]";

    private void DropAll()
    {
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        foreach (var schema in new[] { PlainSchema, HostileSchema })
        foreach (var name in new[] { "hr_customer", ViewOld })
        {
            // A rename that went wrong leaves the view or sequence under either name.
            var target = $"{Q(schema)}.{Q(name)}".Replace("'", "''");
            Exec($"IF OBJECT_ID(N'{target}', 'V') IS NOT NULL DROP VIEW {Q(schema)}.{Q(name)}");
            Exec($"IF OBJECT_ID(N'{target}', 'SO') IS NOT NULL DROP SEQUENCE {Q(schema)}.{Q(name)}");
        }
        foreach (var schema in new[] { PlainSchema, HostileSchema })
        foreach (var table in new[] { "hr_customer", PlainOld, HostileOld })
            Exec($"DROP TABLE IF EXISTS {Q(schema)}.{Q(table)}");
        Exec($"IF SCHEMA_ID(N'{HostileSchema.Replace("'", "''")}') IS NOT NULL DROP SCHEMA {Q(HostileSchema)}");
        Exec($"""
            DECLARE @id INT, @kill NVARCHAR(30);
            DECLARE sessions CURSOR LOCAL FAST_FORWARD FOR
                SELECT session_id FROM sys.dm_exec_sessions WHERE login_name = N'{Login}';
            OPEN sessions;
            FETCH NEXT FROM sessions INTO @id;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                SET @kill = N'KILL ' + CAST(@id AS NVARCHAR(10));
                BEGIN TRY EXEC (@kill); END TRY
                BEGIN CATCH IF ERROR_NUMBER() <> 6106 THROW; END CATCH
                FETCH NEXT FROM sessions INTO @id;
            END
            CLOSE sessions;
            DEALLOCATE sessions;
            DECLARE @waits INT = 0;
            WHILE EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE login_name = N'{Login}') AND @waits < 100
            BEGIN
                WAITFOR DELAY '00:00:00.100';
                SET @waits += 1;
            END
            """);
        Exec($"IF USER_ID('{Login}') IS NOT NULL DROP USER [{Login}]");
        Exec($"IF SUSER_ID('{Login}') IS NOT NULL DROP LOGIN [{Login}]");
        Exec("DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName = 'HiddenRename'");
    }

    [SetUp]
    public void SetUp() => DropAll();

    [TearDown]
    public void TearDown() => DropAll();

    private static string Json(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // The old table with three rows, deployed by the test account; then the package renames it to hr_customer, and the
    // deploy account can change tables but is denied VIEW DEFINITION on the old one.
    private void ArrangeTheRename(string schema, string oldName)
    {
        if (schema != PlainSchema) Exec($"CREATE SCHEMA {Q(schema)}");
        WritePackage("");
        WriteFile("Tables", "hr_old.json", $$"""
            { "Name": "{{Json(Q(oldName))}}", "Schema": "{{Json(Q(schema))}}",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_hr_old]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);
        Deploy();
        Exec($"INSERT INTO {Q(schema)}.{Q(oldName)} VALUES (1), (2), (3)");
        Exec($"""
            CREATE LOGIN [{Login}] WITH PASSWORD = '{_password}', CHECK_POLICY = OFF;
            CREATE USER [{Login}] FOR LOGIN [{Login}];
            ALTER ROLE db_datareader ADD MEMBER [{Login}];
            ALTER ROLE db_datawriter ADD MEMBER [{Login}];
            ALTER ROLE db_ddladmin ADD MEMBER [{Login}];
            GRANT VIEW DEFINITION TO [{Login}];
            GRANT EXECUTE TO [{Login}];
            DENY VIEW DEFINITION ON {Q(schema)}.{Q(oldName)} TO [{Login}];
            """);
        System.IO.File.Delete(System.IO.Path.Join(TemplateDir, "Tables", "hr_old.json"));
        WriteFile("Tables", "hr_customer.json", $$"""
            { "Name": "[hr_customer]", "Schema": "{{Json(Q(schema))}}", "OldName": "{{Json(Q(oldName))}}",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_hr_customer]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);
    }

    private long Tables(string schema, string name) =>
        Count($"SELECT COUNT(*) FROM sys.tables WHERE name = N'{name.Replace("'", "''")}' AND schema_id = SCHEMA_ID(N'{schema.Replace("'", "''")}')");

    [TestCase(PlainSchema, PlainOld, false)]
    [TestCase(PlainSchema, PlainOld, true)]
    [TestCase(HostileSchema, HostileOld, false)]
    [TestCase(HostileSchema, HostileOld, true)]
    public void ARename_WhoseOldTableIsHiddenFromTheAccount_IsRefused_AndCreatesNothing(string schema, string oldName, bool whatIf)
    {
        ArrangeTheRename(schema, oldName);

        var result = Deploy(whatIf: whatIf, login: (Login, _password), expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Tables(schema, "hr_customer"), Is.EqualTo(0), "no empty table under the new name");
            Assert.That(Count($"SELECT COUNT(*) FROM {Q(schema)}.{Q(oldName)}"), Is.EqualTo(3), "the data stays where it is");
            Assert.That(result.Log.Any(l => l != null
                    && l.Contains($"{Q(schema)}.[hr_customer] declares OldName {Q(schema)}.{Q(oldName)}, which exists but is hidden from this account")
                    && l.Contains($"Grant VIEW DEFINITION on {Q(schema)}.{Q(oldName)}")), Is.True,
                "the refusal names both tables, as declared, and the grant; log: " + string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("ERROR"))));
        });
    }

    // The refusal is for a hidden table only: once the account can see it, the same deploy renames it with its rows.
    [TestCase(PlainSchema, PlainOld)]
    [TestCase(HostileSchema, HostileOld)]
    public void ARename_WhoseOldTableTheAccountCanSee_Renames(string schema, string oldName)
    {
        ArrangeTheRename(schema, oldName);
        Exec($"REVOKE VIEW DEFINITION ON {Q(schema)}.{Q(oldName)} FROM [{Login}]");

        Deploy(login: (Login, _password));

        Assert.Multiple(() =>
        {
            Assert.That(Tables(schema, oldName), Is.EqualTo(0));
            Assert.That(Count($"SELECT COUNT(*) FROM {Q(schema)}.[hr_customer]"), Is.EqualTo(3), "renamed with its rows");
        });
    }

    // A declared old name that does not exist, with the same characters: the probe reads it as absent (208), so the deploy
    // creates the new table and refuses nothing.
    [TestCase(PlainSchema, PlainOld)]
    [TestCase(HostileSchema, HostileOld)]
    public void ARename_WhoseOldTableDoesNotExist_CreatesTheNewTable(string schema, string oldName)
    {
        if (schema != PlainSchema) Exec($"CREATE SCHEMA {Q(schema)}");
        WritePackage("");
        WriteFile("Tables", "hr_customer.json", $$"""
            { "Name": "[hr_customer]", "Schema": "{{Json(Q(schema))}}", "OldName": "{{Json(Q(oldName))}}",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_hr_customer]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);

        Deploy();

        Assert.That(Tables(schema, "hr_customer"), Is.EqualTo(1));
    }

    // An old name that is not a table (a view or a sequence of that name) was renamed to the declared table's name and
    // recorded as a table rename, and the deploy went on to treat the view as the table. It is refused, naming what the
    // old name is, and nothing is renamed or created.
    [TestCase("VIEW", false)]
    [TestCase("VIEW", true)]
    [TestCase("SEQUENCE", false)]
    public void ARename_WhoseOldNameIsNotATable_IsRefused_AndRenamesNothing(string kind, bool whatIf)
    {
        Exec(kind == "VIEW" ? $"CREATE VIEW [dbo].{Q(ViewOld)} AS SELECT 1 AS id" : $"CREATE SEQUENCE [dbo].{Q(ViewOld)} AS INT START WITH 1");
        WritePackage("");
        WriteFile("Tables", "hr_customer.json", $$"""
            { "Name": "[hr_customer]", "Schema": "[dbo]", "OldName": "{{Q(ViewOld)}}",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_hr_customer]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);

        var result = Deploy(whatIf: whatIf, expectSuccess: false);

        var what = kind == "VIEW" ? "a view" : "a sequence";
        Assert.Multiple(() =>
        {
            Assert.That(result.Failure, Is.Not.Null, "the deploy is refused");
            Assert.That(result.Audit.Where(r => r.ObjectType == "table" && r.Action is "renamed" or "wouldRename"), Is.Empty, "no table rename is recorded");
            Assert.That(Tables(PlainSchema, "hr_customer"), Is.EqualTo(0), "nothing is created or renamed under the new name");
            Assert.That(Count($"SELECT COUNT(*) FROM sys.objects WHERE name = N'{ViewOld}' AND schema_id = SCHEMA_ID(N'dbo')"), Is.EqualTo(1), "the old name keeps its object");
            Assert.That(result.Log.Any(l => l != null && l.Contains($"[dbo].[hr_customer] declares OldName [dbo].{Q(ViewOld)}, which is {what}, not a table")), Is.True,
                "the refusal names the old object and what it is; log: " + string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("ERROR"))));
        });
    }
}
