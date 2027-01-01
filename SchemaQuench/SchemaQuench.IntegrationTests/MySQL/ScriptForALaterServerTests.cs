// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

/// <summary>MySQL 5.7 has neither of the two ways a script of DataTongs reads its rows, and answered with a syntax error.</summary>
[Category("MySQL")]
[NonParallelizable]
public class ScriptForALaterServerTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ProductName => "ScriptForALaterServer";

    [TearDown]
    public void DropIt() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.sls_row");

    [TestCase("OlderRelease/2026.12.0/MySQL-ChunkedDataScript.sql", "a recursive query")]
    [TestCase("OlderReleaseMergeScripts/2026.12.0/MySql-InsertUpdate.sql", "JSON_TABLE")]
    public void AScriptOfDataTongs_IsRefusedByPreviewAndDeploy(string script, string reads)
    {
        if (Count("SELECT CAST(SUBSTRING_INDEX(VERSION(), '.', 1) AS UNSIGNED)") >= 8) Assert.Ignore("This server runs the script.");
        DropIt();
        Exec($"CREATE TABLE `{MainDb}`.sls_row (id INT NULL, n INT NULL, a VARCHAR(20) NULL, v INT NULL, b BIGINT NULL, t VARCHAR(200) NULL)");
        WritePackage("""{ "FolderPath": "Table Data", "QuenchSlot": "TableData" }""", "Tables", "Table Data");
        WriteFile("Table Data", "Populate row.sql", File.ReadAllText(Path.Join(TestContext.CurrentContext.TestDirectory, "Fixtures", script))
            .Replace("`nkd_db`", $"`{MainDb}`").Replace("`nkd_old`", "`sls_row`").Replace("`dt`", "`sls_row`"));

        foreach (var whatIf in new[] { true, false })
        {
            var log = string.Join("\n", Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true).Log);
            Assert.That(log, Does.Contain($"Populate row.sql was written by DataTongs and is not run: it reads its rows with {reads}, which MySQL has from 8.0 on, and this server is MySQL 5.7.").And.Not.Contain("SQL syntax"), $"preview: {whatIf}");
        }
        Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.sls_row"), Is.Zero);
    }
}
