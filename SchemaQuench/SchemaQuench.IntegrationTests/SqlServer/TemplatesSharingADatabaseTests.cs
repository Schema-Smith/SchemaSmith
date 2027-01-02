// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
public class TemplatesSharingADatabaseTests : SchemaTemplateSharingADatabaseSharedTests
{
    protected override string OwnSchema => "[dbo]";
    protected override Platform Platform => Platform.SqlServer;
    protected override string ProductPlatform => "MSSQL";
    protected override string AdminDatabase => "master";
    protected override string DatabaseColumn => "TABLE_CATALOG";
    protected override string IdentificationScript => "SELECT [name] FROM sys.databases WHERE [name] = '{{ShareDB}}'";
    protected override string CurrentDatabaseScript => "SELECT DB_NAME()";
    protected override string TableFileName(string table) => $"dbo.{table}.json";
    protected override string TableJson(string table) => $$"""
        { "Schema": "[dbo]", "Name": "[{{table}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[code]", "DataType": "NVARCHAR(50)", "Nullable": true } ],
          "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" },
                       { "Name": "[IX_{{table}}_code]", "IndexColumns": "[code]" } ] }
        """;
    protected override string Qualified(string table) => $"[dbo].[{table}]";
    protected override string CreateDatabaseSql(string db) => $"CREATE DATABASE [{db}]";
    protected override void DropTheDatabase(string db)
    {
        using var master = Open(AdminDatabase);
        using var command = master.CreateCommand();
        Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(command, db);
    }
}
