// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class IdenticalIndexTests : IdenticalIndexSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";

    // The XML ingest encoding has an index-only procedure of its own.
    [TestCase("ix_ident_a ix_ident_b", "ix_ident_c", false)]
    [TestCase("ix_ident_a ix_ident_b", "ix_ident_c", true)]
    public void IdenticalIndexes_AreEachRenamedOnce_OnTheLegacyEncoding(string from, string to, bool indexOnly) =>
        Converges(from, to, indexOnly, ["dropped", "renamed"], Legacy);

    private static readonly Dictionary<string, string> Legacy = new() { ["Target:CompatEncoding"] = "legacy" };

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void IdenticalXmlIndexes_AreEachRenamedOnce(bool indexOnly, bool legacy)
    {
        const string names = "SELECT ISNULL(STUFF((SELECT ' ' + name FROM sys.xml_indexes WHERE [object_id] = OBJECT_ID('dbo.ident_ix_one') AND secondary_type IS NOT NULL ORDER BY name FOR XML PATH('')), 1, 1, ''), '')";
        var settings = legacy ? Legacy : null;
        void Write(bool only, params string[] secondaries)
        {
            WritePackageWith(only ? ", \"IndexOnlyTableQuenches\": true" : "", "");
            WriteFile("Tables", "ident_ix_one.json", $$"""
                { "Schema": "dbo", "Name": "ident_ix_one",
                  "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "x", "DataType": "XML", "Nullable": true } ],
                  "Indexes": [ { "Name": "pk_ident_ix_one", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "id" } ],
                  "XmlIndexes": [ { "Name": "xp", "IsPrimary": true, "Column": "x" },
                    {{string.Join(", ", secondaries.Select(s => $"{{ \"Name\": \"{s}\", \"IsPrimary\": false, \"Column\": \"x\", \"PrimaryIndex\": \"xp\", \"SecondaryIndexType\": \"VALUE\" }}"))}} ] }
                """);
        }

        Write(false, "xa", "xb");
        Deploy(settings: settings);
        Assert.That(Scalar(names), Is.EqualTo("xa xb"), "precondition: both exist");

        Write(indexOnly, "xc");
        Deploy(settings: settings);
        Assert.That(Scalar(names), Is.EqualTo("xc"), "merged");

        Write(indexOnly, "xd", "xe");
        Deploy(settings: settings);
        Assert.That(Scalar(names), Is.EqualTo("xd xe"), "split");
    }
}
