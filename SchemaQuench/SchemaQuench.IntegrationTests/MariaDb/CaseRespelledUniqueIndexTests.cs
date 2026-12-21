// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

// Some MariaDB patches keep an index's old spelling when one statement drops it and adds it under a name that differs
// only by case, so a unique index respelled that way must not take the one-statement replace there: it would be
// replaced on every deploy and never converge.
[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class CaseRespelledUniqueIndexTests : ObjectScriptDeployFixture
{
    private const string Table = "crs_t";

    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "CaseRespelledUniqueIndexProduct";

    [SetUp]
    [TearDown]
    public void DropIt() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`");

    private void WriteTable(string indexName) =>
        WriteFile("Tables", Table + ".json", $$"""
            { "Name": "{{Table}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "{{indexName}}", "Unique": true, "IndexColumns": "a" } ] }
            """);

    [TestCase(false)]
    [TestCase(true)]
    public void AUniqueIndexRespelledOnlyByCase_Converges(bool indexOnly)
    {
        WritePackage("");
        WriteTable("UX_A");
        Deploy();
        Exec($"INSERT INTO `{MainDb}`.`{Table}` (id, a) VALUES (1, 1), (2, 2)");

        if (indexOnly) WritePackageWith(", \"IndexOnlyTableQuenches\": true", "");
        WriteTable("ux_a");
        Deploy();
        var again = Deploy();

        var touched = again.Log.Where(l => l.Contains("ux_a", StringComparison.OrdinalIgnoreCase)
                                           && (l.Contains("Replac") || l.Contains("Drop") || l.Contains("Creat") || l.Contains("Add"))).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(touched, Is.Empty, "a deploy of the same package changes nothing: " + string.Join(" | ", again.Log));
            Assert.That(Scalar($"SELECT MAX(INDEX_NAME) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND INDEX_NAME <> 'PRIMARY'"),
                Is.EqualTo("ux_a"), "the package's spelling");
            Assert.That(Count($"SELECT COUNT(DISTINCT INDEX_NAME) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND NON_UNIQUE = 0 AND INDEX_NAME <> 'PRIMARY'"),
                Is.EqualTo(1), "one unique index on a");
        });
    }
}
