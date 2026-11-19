// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
public class TemplatesSharingADatabaseTests : TemplatesSharingADatabaseSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string ProductPlatform => "MySQL";
    protected override string AdminDatabase => "information_schema";
    protected override string DatabaseColumn => "table_schema";
    protected override string IdentificationScript => "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = '{{ShareDB}}'";
    protected override string CurrentDatabaseScript => "SELECT DATABASE()";
    protected override string TableFileName(string table) => $"{table}.json";
    protected override string TableJson(string table) => MySqlFamilyTable(table);
    protected override string Qualified(string table) => $"`{table}`";
    protected override string CreateDatabaseSql(string db) => $"CREATE DATABASE `{db}`";
    protected override string DropDatabaseSql(string db) => $"DROP DATABASE IF EXISTS `{db}`";

    internal static string MySqlFamilyTable(string table) => $$"""
        { "Name": "{{table}}",
          "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "code", "DataType": "VARCHAR(50)", "Nullable": true } ],
          "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                       { "Name": "ix_{{table}}_code", "IndexColumns": "code" } ] }
        """;
}
