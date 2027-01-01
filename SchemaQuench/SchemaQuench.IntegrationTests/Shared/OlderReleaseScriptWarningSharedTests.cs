// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A script that DataTongs 2026.12.0 or earlier wrote leaves it to MySQL and MariaDB to find a row that is there, by a primary key or a
/// unique index. Without one it adds a changed row beside the old one, exit code 0, and nothing said so.
/// </summary>
[NonParallelizable]
public abstract class OlderReleaseScriptWarningSharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "OlderReleaseScriptWarning";

    private const string AddsAgain = "a row that is there can be added again beside the old one";

    [SetUp]
    public void TheScript()
    {
        DropIt();
        WritePackage("""{ "FolderPath": "Table Data", "QuenchSlot": "TableData" }""", "Tables", "Table Data");
        WriteFile("Table Data", "Populate dt.sql", File.ReadAllText(
            Path.Join(TestContext.CurrentContext.TestDirectory, "Fixtures", "OlderRelease", "2026.12.0", "MySQL-ChunkedDataScript.sql"), Encoding.UTF8));
    }

    [TearDown]
    public void DropIt() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.dt");

    private void Create(string index) => Exec($"CREATE TABLE `{MainDb}`.dt (pk INT AUTO_INCREMENT PRIMARY KEY, id INT NOT NULL, n INT NULL, b BIGINT NULL, t VARCHAR(200) NULL{index})");

    private string[] Warned(bool whatIf) =>
        [.. Deploy(whatIf: whatIf, deliverData: true).Log.Where(l => l != null && l.Contains(AddsAgain, StringComparison.Ordinal))];

    // The table's own key is not in the data, so the server cannot find a row by it.
    [TestCase("")]
    [TestCase(", INDEX ix (id)")]
    [TestCase(", UNIQUE INDEX ux (id, pk)")]
    public void WithoutAUniqueIndexOnTheData_ItIsWarnedOf(string index)
    {
        Create(index);

        Assert.That(Warned(whatIf: true), Has.One.Contains("Populate dt.sql is delivered by a script that DataTongs 2026.12.0 or earlier wrote. It finds a row of `dt` only by a primary key or a unique index"), "preview");
        Assert.That(Warned(whatIf: false), Has.One.Contains("   Templates/Main/Table Data/Populate dt.sql: "), "deploy, which names the script by its place in the package");

        Exec($"UPDATE `{MainDb}`.dt SET n = 0 WHERE id = 1");
        Deploy(deliverData: true);
        Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.dt WHERE id = 1"), Is.EqualTo(2), "what the warning is about");
    }

    [TestCase(", UNIQUE INDEX ux (id)")]
    [TestCase(", UNIQUE INDEX ux (n, id)")]
    public void WithAUniqueIndexOnTheData_ItIsNot(string index)
    {
        Create(index);

        Assert.That(Warned(whatIf: true).Concat(Warned(whatIf: false)), Is.Empty);
    }

    // The table is made by the same run, so a preview goes by its file.
    [TestCase("\"Unique\": false, \"IndexColumns\": \"id\"", 1)]
    [TestCase("\"Unique\": true, \"IndexColumns\": \"id DESC\"", 0)]
    [TestCase("\"Unique\": true, \"IndexColumns\": \"`t`(20),`id`\"", 0)]
    public void APreview_OfATableThatIsNotThereYet_GoesByItsFile(string index, int warnings)
    {
        WriteFile("Tables", "dt.json", $$"""
            { "Name": "dt", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "n", "DataType": "INT", "Nullable": true }, { "Name": "b", "DataType": "BIGINT", "Nullable": true }, { "Name": "t", "DataType": "VARCHAR(200)", "Nullable": true } ],
              "Indexes": [ { "Name": "ix_dt", {{index}} } ] }
            """);

        Assert.That(Warned(whatIf: true), Has.Length.EqualTo(warnings), "preview");
        Assert.That(Warned(whatIf: false), Has.Length.EqualTo(warnings), "deploy");
    }
}
