// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
public class TargetsApartOnlyInCaseTests : TargetsApartOnlyInCaseSharedTests
{
    private readonly string _database = "apart_case_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.SqlServer;
    protected override string AdminDatabase => "master";
    protected override string ProductName => "ApartInCaseSql";

    [OneTimeSetUp]
    public void CreateTheDatabase() => Exec(AdminDatabase, $"CREATE DATABASE [{_database}] COLLATE Latin1_General_100_CS_AS");

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        using var connection = Open(AdminDatabase);
        using var command = connection.CreateCommand();
        Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(command, _database);
    }

    // #977
    [Test]
    public void TwoTenantSchemas_EachGetTheirTable()
    {
        Exec(_database, "CREATE SCHEMA [Sales]");
        Exec(_database, "CREATE SCHEMA [sales]");
        WritePackage($$"""
            { "Name": "Main", "DatabaseIdentificationScript": "SELECT '{{_database}}'",
              "SchemaIdentificationScript": "SELECT name FROM sys.schemas WHERE LOWER(name) = 'sales' ORDER BY name", "ScriptFolders": [] }
            """, ("Tables/orders.json", """
            { "Name": "[orders]", "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[pk_orders]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """));

        Deploy();
        Deploy();

        Assert.That(Scalar(_database, "SELECT COUNT(*) FROM sys.tables WHERE name = 'orders' AND SCHEMA_NAME(schema_id) IN ('Sales', 'sales')"), Is.EqualTo(2));
    }
}
