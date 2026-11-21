// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// v1.x and v2.0.0 recorded a run-once script with no template or schema name; the kindle that added those columns left
/// them blank. The read that finds completed scripts matched only the active template's name, so upgrading straight from
/// those releases ran every recorded migration again.
/// </summary>
public abstract class LegacyRunOnceRecordSharedTests : ObjectScriptDeployFixture
{
    private string RunOnceTable => Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "SchemaSmith.CompletedMigrationScripts",
        Platform.PostgreSQL => "\"SchemaSmith\".\"CompletedMigrationScripts\"",
        _ => $"`{MainDb}`.SchemaSmith_CompletedMigrationScripts",
    };

    // The test database is shared with other fixtures' products.
    private string Mine => Platform.GetBasePlatform() == Platform.PostgreSQL
        ? $"\"ProductName\" = '{ProductName}' AND \"ScriptPath\" LIKE '%001_backfill.sql'"
        : $"ProductName = '{ProductName}' AND ScriptPath LIKE '%001_backfill.sql'";

    [Test]
    public void ARunOnceScriptRecordedBeforeTemplateNamesExisted_DoesNotRunAgain()
    {
        WritePackage("""{ "FolderPath": "After", "QuenchSlot": "After" }""", "After");
        WriteFile("After", "001_backfill.sql", "SELECT 1;");
        var first = Deploy();
        Assert.That(first.Log, Has.Some.Contains("001_backfill.sql"), "the first deploy runs the script");
        Assert.That(Count($"SELECT COUNT(*) FROM {RunOnceTable} WHERE {Mine} AND template_name = 'Main'"), Is.EqualTo(1), "and records it for its template");

        // The record as v1.x or v2.0.0 left it.
        Exec($"UPDATE {RunOnceTable} SET template_name = '', schema_name = '' WHERE {Mine}");

        var second = Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(second.Log, Has.Some.Contains("Skipping (previously quenched)").And.Some.Contains("001_backfill.sql"));
            Assert.That(second.Log, Has.None.Match(@"Quenching .*001_backfill\.sql"), "the script did not run again");
            Assert.That(Count($"SELECT COUNT(*) FROM {RunOnceTable} WHERE {Mine}"), Is.EqualTo(1), "and no second record was written");
        });
    }
}
