// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class SchemaTemplateCrossTenantTests : SchemaTemplateCrossTenantSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "CrossTenantProduct";

    protected override string CreateTenantsSql(string first, string second, string typeSchema) =>
        $"EXEC('CREATE SCHEMA [{first}]'); EXEC('CREATE SCHEMA [{second}]'); EXEC('CREATE TYPE [{typeSchema}].[Phone] FROM VARCHAR(20) NULL');";

    protected override string DropTenantsSql(string first, string second) => $@"
DECLARE @sql NVARCHAR(MAX) = N'';
SELECT @sql += N'ALTER TABLE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N' DROP CONSTRAINT ' + QUOTENAME(fk.name) + N';'
  FROM sys.foreign_keys fk JOIN sys.tables t ON fk.parent_object_id = t.object_id JOIN sys.schemas s ON t.schema_id = s.schema_id
 WHERE s.name IN (N'{first}', N'{second}');
SELECT @sql += N'DROP TABLE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N';'
  FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE s.name IN (N'{first}', N'{second}');
SELECT @sql += N'DROP TYPE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(ty.name) + N';'
  FROM sys.types ty JOIN sys.schemas s ON ty.schema_id = s.schema_id WHERE ty.is_user_defined = 1 AND s.name IN (N'{first}', N'{second}');
SELECT @sql += N'DROP SCHEMA ' + QUOTENAME(name) + N';' FROM sys.schemas WHERE name IN (N'{first}', N'{second}');
EXEC sp_executesql @sql;
IF OBJECT_ID('SchemaSmith.ProductOwnership', 'U') IS NOT NULL DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName = N'{ProductName}';";

    protected override string TenantTypeName(string schema) => $"[{schema}].[Phone]";
    protected override string Declared(string name) => $"[{name}]";

    protected override string CustomersJson(string schemaProperty) => $$"""
        { {{schemaProperty}} "Name": "[Customers]",
          "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ],
          "Indexes": [ { "Name": "[PK_Customers]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
        """;

    protected override string OrdersJson(string relatedTableSchemaProperty, string phoneType) => $$"""
        { "Name": "[Orders]",
          "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false },
                       { "Name": "[CustomerId]", "DataType": "INT", "Nullable": true },
                       { "Name": "[Phone]", "DataType": "{{phoneType}}", "Nullable": true } ],
          "Indexes": [ { "Name": "[PK_Orders]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ],
          "ForeignKeys": [ { "Name": "[FK_Orders_Customers]", "Columns": "[CustomerId]", {{relatedTableSchemaProperty}} "RelatedTable": "[Customers]", "RelatedColumns": "[Id]" } ] }
        """;

    protected override string TableCountSql(string schema) =>
        $"SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE s.name = N'{schema}'";

    protected override string ForeignKeyTargetSchemaSql(string schema) => $@"
SELECT rs.name FROM sys.foreign_keys fk
  JOIN sys.tables t ON fk.parent_object_id = t.object_id JOIN sys.schemas s ON t.schema_id = s.schema_id
  JOIN sys.tables r ON fk.referenced_object_id = r.object_id JOIN sys.schemas rs ON r.schema_id = rs.schema_id
 WHERE s.name = N'{schema}' AND t.name = N'Orders'";
}
