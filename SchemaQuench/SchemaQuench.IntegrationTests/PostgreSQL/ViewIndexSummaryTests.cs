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

    protected override void WriteView(string definitionTail = "", string clusteredKey = "id")
    {
        WritePackage("", "Materialized Views");
        WriteFile("Tables", $"public.{Prefix}_t.json", $$"""
            { "Schema": "public", "Name": "{{Prefix}}_t", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "integer", "Nullable": false } ] }
            """);
        WriteFile("Materialized Views", $"public.{Prefix}_v.json", $$"""
            { "Schema": "public", "Name": "{{Prefix}}_v", "Definition": "SELECT id, a FROM public.{{Prefix}}_t{{definitionTail}}",
              "Indexes": [ { "Name": "{{Prefix}}_declared", "IndexColumns": "{{clusteredKey}}" } ] }
            """);
    }

    protected override void DropObjects() =>
        Exec($"DROP MATERIALIZED VIEW IF EXISTS public.{Prefix}_v; DROP TABLE IF EXISTS public.{Prefix}_t;");

    protected override void MakeTheIndexByHand() => Exec($"CREATE INDEX {HandMade} ON public.{Prefix}_v (a, id)");
    protected override bool TheIndexIsThere() => Count($"SELECT count(*) FROM pg_indexes WHERE indexname = '{HandMade}'") == 1;
}
