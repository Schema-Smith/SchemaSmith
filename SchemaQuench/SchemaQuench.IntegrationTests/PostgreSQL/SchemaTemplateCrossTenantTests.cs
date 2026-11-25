// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class SchemaTemplateCrossTenantTests : SchemaTemplateCrossTenantSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "CrossTenantProduct";

    protected override string CreateTenantsSql(string first, string second, string typeSchema) =>
        $"CREATE SCHEMA \"{first}\"; CREATE SCHEMA \"{second}\"; CREATE DOMAIN \"{typeSchema}\".phone AS varchar(20);";

    protected override string DropTenantsSql(string first, string second) =>
        $"DROP SCHEMA IF EXISTS \"{first}\" CASCADE; DROP SCHEMA IF EXISTS \"{second}\" CASCADE; " +
        $"DELETE FROM \"SchemaSmith\".\"ProductOwnership\" WHERE \"ProductName\" = '{ProductName}';";

    // Unquoted, as an author would write it: PostgreSQL folds it to the lowercase tenant name.
    protected override string TenantTypeName(string schema) => $"{schema}.phone";
    protected override string Declared(string name) => name;

    protected override string CustomersJson(string schemaProperty) => $$"""
        { {{schemaProperty}} "Name": "customers",
          "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false } ],
          "Indexes": [ { "Name": "pk_customers", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
        """;

    protected override string OrdersJson(string relatedTableSchemaProperty, string phoneType) => $$"""
        { "Name": "Orders",
          "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false },
                       { "Name": "customer_id", "DataType": "integer", "Nullable": true },
                       { "Name": "Phone", "DataType": "{{phoneType}}", "Nullable": true } ],
          "Indexes": [ { "Name": "pk_orders", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
          "ForeignKeys": [ { "Name": "fk_orders_customers", "Columns": "customer_id", {{relatedTableSchemaProperty}} "RelatedTable": "customers", "RelatedColumns": "id" } ] }
        """;

    protected override string TableCountSql(string schema) =>
        $"SELECT COUNT(*) FROM pg_tables WHERE schemaname = '{schema}'";

    protected override string ForeignKeyTargetSchemaSql(string schema) => $@"
SELECT rn.nspname FROM pg_constraint c
  JOIN pg_class t ON c.conrelid = t.oid JOIN pg_namespace n ON t.relnamespace = n.oid
  JOIN pg_class r ON c.confrelid = r.oid JOIN pg_namespace rn ON r.relnamespace = rn.oid
 WHERE c.contype = 'f' AND n.nspname = '{schema}' AND t.relname = 'Orders'";
}
