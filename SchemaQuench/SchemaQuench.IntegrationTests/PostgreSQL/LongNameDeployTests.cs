// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.PostgreSQL;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// PostgreSQL cuts a name over 63 bytes. The first deploy made the objects under the cut names, and every later one looked
/// for the declared names, found nothing and failed creating them again.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class LongNameDeployTests : ObjectScriptDeployFixture
{
    private static readonly string Filler = new('x', 60);

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "LongNameDeploy";

    private static string Name(string prefix) => prefix + Filler + "_the_end";
    private static string Stored(string prefix) => Name(prefix)[..63];

    [SetUp]
    [OneTimeTearDown]
    public void DropObjects()
    {
        Exec($"DROP TABLE IF EXISTS public.\"{Stored("lna")}\", public.\"{Stored("lnb")}\" CASCADE");
        Exec($"DROP TYPE IF EXISTS public.\"{Stored("lne")}\"");
        Exec($"DROP SEQUENCE IF EXISTS public.\"{Stored("lns")}\"");
    }

    private void Write(bool all)
    {
        WritePackage("""{ "FolderPath": "Enum Types", "QuenchSlot": "Objects", "ObjectType": "EnumTypes" }, { "FolderPath": "Sequences", "QuenchSlot": "Objects", "ObjectType": "Sequences" }""", "Enum Types", "Sequences");
        WriteFile("Enum Types", "e.json", $$"""{ "Schema": "public", "Name": "{{Name("lne")}}", "Values": [ "a", "b" ] }""");
        WriteFile("Sequences", "s.json", $$"""{ "Schema": "public", "Name": "{{Name("lns")}}", "DataType": "bigint" }""");
        WriteFile("Tables", "a.json", $$"""
            { "Schema": "public", "Name": "{{Name("lna")}}", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "{{Name("lnv")}}", "DataType": "integer", "Nullable": true } ],
              "Indexes": [ { "Name": "{{Name("lnpka")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "a.tabledata", "MergeType": "Insert/Update" } }
            """);
        WriteFile("", "a.tabledata", $$"""[ { "id": 1, "{{Name("lnv")}}": 5 } ]""");
        WriteFile("Tables", "b.json", $$"""
            { "Schema": "public", "Name": "{{Name("lnb")}}",
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "{{Name("lnc")}}", "DataType": "integer", "Nullable": true } ],
              "Indexes": [ { "Name": "{{Name("lnpkb")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }{{(all ? $$""", { "Name": "{{Name("lnix")}}", "IndexColumns": "\"{{Name("lnc")}}\" DESC", "IncludeColumns": "id" }""" : "")}} ],
              "CheckConstraints": [ {{(all ? $$"""{ "Name": "{{Name("lnck")}}", "Expression": "\"{{Name("lnc")}}\" > 0" }""" : "")}} ],
              "Statistics": [ {{(all ? $$"""{ "Name": "{{Name("lnst")}}", "StatisticsColumns": "id,{{Name("lnc")}}" }""" : "")}} ],
              "ForeignKeys": [ {{(all ? $$"""{ "Name": "{{Name("lnfk")}}", "Columns": "{{Name("lnc")}}", "RelatedTableSchema": "public", "RelatedTable": "{{Name("lna")}}", "RelatedColumns": "id" }""" : "")}} ] }
            """);
    }

    private long LongParts() => Count($"""
        SELECT (SELECT COUNT(*) FROM pg_constraint WHERE conrelid = 'public."{Stored("lnb")}"'::regclass AND conname IN ('{Stored("lnck")}', '{Stored("lnfk")}'))
             + (SELECT COUNT(*) FROM pg_index WHERE indrelid = 'public."{Stored("lnb")}"'::regclass AND NOT indisprimary)
             + (SELECT COUNT(*) FROM pg_statistic_ext WHERE stxrelid = 'public."{Stored("lnb")}"'::regclass)
        """);

    [Test]
    public void EveryKindOfLongName_DeploysAgainWithoutAChange_AndGoesWhenThePackageDropsIt()
    {
        Write(all: true);
        var first = Deploy(deliverData: true);
        Assert.That(LongParts(), Is.EqualTo(4), "setup: an index, a check, a foreign key and a statistic");
        Exec($"INSERT INTO public.\"{Stored("lnb")}\" VALUES (7, 1)");

        var second = Deploy(deliverData: true);
        Assert.Multiple(() =>
        {
            Assert.That(first.Log.Any(l => l != null && l.Contains($"'{Name("lnb")}' is deployed as '{Stored("lnb")}'")), Is.True, "the log says which name is stored");
            Assert.That(second.Audit.Where(r => r.Action is not ("ran" or "unchanged" or "delivered")), Is.Empty, "a repeat deploy changes nothing: " + second.DescribeAudit());
            Assert.That(Count($"SELECT COUNT(*) FROM public.\"{Stored("lnb")}\""), Is.EqualTo(1), "the row stays");
            Assert.That(Count($"SELECT COUNT(*) FROM public.\"{Stored("lna")}\" WHERE id = 1 AND \"{Stored("lnv")}\" = 5"), Is.EqualTo(1), "the data is delivered once, the long column too");
        });

        Write(all: false);
        var third = Deploy(settings: new System.Collections.Generic.Dictionary<string, string> { ["DropIndexesRemovedFromProduct"] = "true" });
        Assert.That(LongParts(), Is.Zero, "what the package no longer declares goes; audit: " + third.DescribeAudit());
    }
}
