// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class ViewIndexSummaryTests : ViewIndexSummarySharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";

    protected override void WriteView(string definitionTail = "", string clusteredKey = "id", string columns = "id, a, c", bool withSecond = true)
    {
        WritePackage("", "Materialized Views");
        WriteFile("Tables", $"public.{Prefix}_t.json", $$"""
            { "Schema": "public", "Name": "{{Prefix}}_t", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "integer", "Nullable": false }, { "Name": "c", "DataType": "integer", "Nullable": false } ] }
            """);
        WriteFile("Materialized Views", $"public.{Prefix}_v.json", $$"""
            { "Schema": "public", "Name": "{{Prefix}}_v", "Definition": "SELECT {{columns}} FROM public.{{Prefix}}_t{{definitionTail}}",
              "Indexes": [ { "Name": "{{Prefix}}_declared", "IndexColumns": "{{clusteredKey}}" }{{(withSecond ? $", {{ \"Name\": \"{Second}\", \"IndexColumns\": \"id\" }}" : "")}} ] }
            """);
    }

    protected override void DropObjects() =>
        Exec($"DROP MATERIALIZED VIEW IF EXISTS public.{Prefix}_v; DROP TABLE IF EXISTS public.{Prefix}_t;");

    protected override void MakeTheIndexByHand() => Exec($"""
        CREATE INDEX {HandMade} ON public.{Prefix}_v (c DESC, lower(a::text)) WITH (fillfactor = 80) WHERE a > 0;
        COMMENT ON INDEX public.{HandMade} IS 'it''s mine';
        """);
    protected override bool TheIndexIsThere(string name = HandMade) => Count($"SELECT count(*) FROM pg_indexes WHERE indexname = '{name}'") == 1;
    protected override string TheIndexAsMade() => (string)Scalar(
        $"SELECT COALESCE((SELECT pg_get_indexdef(oid) || ' ' || COALESCE(obj_description(oid, 'pg_class'), '') FROM pg_class WHERE relname = '{HandMade}'), '')");
    protected override void RecordTheIndexForAnotherProduct() => Exec($"""
        INSERT INTO "SchemaSmith"."ProductOwnership" ("Schema", "TableName", "IndexName", "ProductName", template_name)
        VALUES ('public', '{Prefix}_v', '{HandMade}', 'Another', 'Main')
        """);
    protected override void ForgetWhoMadeTheIndexes() =>
        Exec($"DELETE FROM \"SchemaSmith\".\"ProductOwnership\" WHERE \"TableName\" = '{Prefix}_v' AND \"IndexName\" IS NOT NULL");
}
