// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// The record that a run-once script has run names a product and a template. The database reads names that differ in case or
/// accents as one, so one template's record, or one product's, counted for another's script, and clearing one lost the other.
/// </summary>
public abstract class RunOnceRecordOwnerSharedTests : ObjectScriptDeployFixture
{
    private const string Product = "RunOnceOwner";
    private const string Respelled = "runonceowner";
    private const string EndsInABackslash = "RunOnceOwner\\";
    private const string Script = "Migs/one.sql";

    private string _productName = Product;
    protected sealed override string ProductName => _productName;

    private bool IsPostgreSql => Platform.GetBasePlatform() == Platform.PostgreSQL;
    private string RanTable => Platform.GetBasePlatform() switch { Platform.SqlServer => "dbo.", Platform.PostgreSQL => "public.", _ => "" } + "run_once_owner_ran";
    private string ProductColumn => IsPostgreSql ? "\"ProductName\"" : "ProductName";

    private string RunOnceTable => Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "SchemaSmith.CompletedMigrationScripts",
        Platform.PostgreSQL => "\"SchemaSmith\".\"CompletedMigrationScripts\"",
        _ => $"`{MainDb}`.SchemaSmith_CompletedMigrationScripts",
    };

    [SetUp]
    public void StartWithNothingRun()
    {
        Cleanup();
        Exec($"CREATE TABLE {RanTable} (what VARCHAR(20))");
        _productName = Product;
    }

    [TearDown]
    public void Cleanup()
    {
        Exec($"DROP TABLE IF EXISTS {RanTable}");
        var backslash = Platform.GetBasePlatform() == Platform.MySQL ? EndsInABackslash.Replace("\\", "\\\\") : EndsInABackslash;
        try { Exec($"DELETE FROM {RunOnceTable} WHERE {ProductColumn} IN ('{Product}', '{Respelled}', '{backslash}')"); }
        catch (System.Data.Common.DbException) { /* the database was never kindled */ }
    }

    private void WriteTemplates(string product, params (string Name, string Says, string Script)[] templates)
    {
        _productName = product;
        if (Directory.Exists(PackageDir)) Directory.Delete(PackageDir, true);
        for (var i = 0; i < templates.Length; i++)
        {
            var folder = Path.Join(PackageDir, "Templates", $"T{i}");
            var script = Path.Join(folder, templates[i].Script);
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            File.WriteAllText(Path.Join(folder, "Template.json"), $$"""
                { "Name": "{{templates[i].Name}}", "DatabaseIdentificationScript": "SELECT '{{MainDb}}'",
                  "ScriptFolders": [ { "FolderPath": "Migs", "QuenchSlot": "Before" } ] }
                """);
            File.WriteAllText(script, $"INSERT INTO {RanTable} (what) VALUES ('{templates[i].Says}');");
        }
        File.WriteAllText(Path.Join(PackageDir, "Product.json"), $$"""
            { "Name": "{{product.Replace("\\", "\\\\")}}", "Platform": "{{Platform}}", "TemplateOrder": [ {{string.Join(", ", templates.Select((_, i) => $"\"T{i}\""))}} ] }
            """);
    }

    private DriftRun Run(string switches = "", bool warningsFail = false, params (string Key, string Value)[] settings)
    {
        var run = RunDrift(switches: warningsFail ? "--ExitNonZeroOnWarning" : switches, settings: settings.ToDictionary(s => s.Key, s => s.Value));
        Assert.That(run.ExitCode, Is.EqualTo(warningsFail ? 1 : 0), run.Describe());
        return run;
    }

    private string[] Ran()
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = $"SELECT what FROM {RanTable}";
        using var reader = cmd.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(0));
        return values.OrderBy(v => v, StringComparer.Ordinal).ToArray();
    }

    private static List<string> Warnings(DriftRun run) =>
        run.Log.Where(l => l != null && l.StartsWith("WARN ", StringComparison.Ordinal) && l.Contains(Script)).ToList();

    private static readonly string Fifty = new('t', 55);

    private static IEnumerable<TestCaseData> TemplateNames()
    {
        yield return new TestCaseData("Resume", "Résumé").SetArgDisplayNames("apart by accents");
        yield return new TestCaseData(Fifty + "one", Fifty + "two").SetArgDisplayNames("alike for 55 characters");
    }

    [TestCaseSource(nameof(TemplateNames))]
    public void EachOfTwoTemplatesWithNearlyTheSameName_RunsItsScriptOnce(string first, string second)
    {
        WriteTemplates(Product, (first, "one", Script), (second, "two", Script));
        var deploy = Run();
        Assert.That(Warnings(deploy), Is.Empty, "both are new, so there is nothing to warn of");
        Run();
        Run();
        Assert.That(Ran(), Is.EqualTo(new[] { "one", "two" }));
    }

    // On MySQL and MariaDB the backslash took the quote after it into the name, so the record was not found.
    [Test]
    public void AProductWhoseNameEndsInABackslash_RunsItsScriptOnce()
    {
        WriteTemplates(EndsInABackslash, ("Main", "one", Script));
        Run();
        Run();
        Assert.That(Ran(), Is.EqualTo(new[] { "one" }));
    }

    // An earlier release left the second template's script out: the first deploy after the upgrade runs it, and says so.
    [Test]
    public void AScriptSkippedForAnotherTemplatesRecord_RunsWithAWarning_AndThePreviewSaysSoFirst()
    {
        WriteTemplates(Product, ("Resume", "one", Script));
        Run();
        WriteTemplates(Product, ("Resume", "one", Script), ("Résumé", "two", Script));

        var preview = Run("--WhatIf");
        Assert.That(preview.Log, Has.Some.Contains("APPLY").And.Contains("T1"), "the preview lists it as pending");
        Assert.That(Ran(), Is.EqualTo(new[] { "one" }), "a preview runs nothing");
        var deploy = Run(warningsFail: !IsPostgreSql);
        Assert.That(Ran(), Is.EqualTo(new[] { "one", "two" }));

        // PostgreSQL never read one template's record as the other's, so no script of it was skipped.
        foreach (var run in new[] { preview, deploy })
            Assert.That(Warnings(run).Count(l => l.Contains("'Résumé'") && l.Contains("'Resume'")), Is.EqualTo(IsPostgreSql ? 0 : 1), run.Describe());

        Assert.That(Warnings(Run()), Is.Empty, "said by the deploy that runs it only");
        Assert.That(Ran(), Is.EqualTo(new[] { "one", "two" }), "and it runs once");
    }

    [Test]
    public void ATemplateRespelledInCase_IsTheSameTemplate()
    {
        if (IsPostgreSql) Assert.Pass("another case is another template here");
        WriteTemplates(Product, ("Main", "one", Script));
        Run();
        WriteTemplates(Product, ("main", "one", Script));
        Assert.That(Warnings(Run()), Is.Empty);
        Assert.That(Ran(), Is.EqualTo(new[] { "one" }), "the script ran again");
    }

    [Test]
    public void AScriptRecordedForAnotherSpellingOfTheProduct_StaysNotRun_WithAWarningOnEveryDeploy()
    {
        WriteTemplates(Product, ("Main", "one", Script));
        Run();
        WriteTemplates(Respelled, ("Main", "two", Script));
        if (IsPostgreSql)
        {
            Run();
            Assert.That(Ran(), Is.EqualTo(new[] { "one", "two" }), "another case is another product here");
            return;
        }

        foreach (var run in new[] { Run("--WhatIf"), Run(warningsFail: true), Run(warningsFail: true) })
            Assert.That(Warnings(run).Count(l => l.Contains($"'{Product}'")), Is.EqualTo(1), run.Describe());
        Assert.That(Ran(), Is.EqualTo(new[] { "one" }));
        Assert.That(Count($"SELECT COUNT(*) FROM {RunOnceTable} WHERE {ProductColumn} = '{Product}'"), Is.EqualTo(1), "the first product's record is still its own");

        // The way out the warning gives where the other name is this product's earlier one.
        Exec($"UPDATE {RunOnceTable} SET ProductName = '{Respelled}' WHERE ProductName = '{Product}'");
        Assert.That(Warnings(Run()), Is.Empty);
        Assert.That(Ran(), Is.EqualTo(new[] { "one" }));
    }

    // The table is made by the database's rules, one record for two such templates, until a deploy with kindling on changes it.
    private void PutTheTableBackAsAnEarlierReleaseMadeIt()
    {
        if (Platform.GetBasePlatform() == Platform.MySQL)
        {
            var collation = Scalar($"SELECT COLLATION_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'SchemaSmith_CompletedMigrationScripts' AND COLUMN_NAME = 'ScriptPath'");
            Exec($"ALTER TABLE {RunOnceTable} DROP INDEX uk_script, DROP INDEX ix_completedmigrationscripts_slot_scope, MODIFY template_name VARCHAR(255) COLLATE {collation} NOT NULL DEFAULT '', "
                 + "ADD UNIQUE INDEX uk_script (ProductName, QuenchSlot, ScriptPath(200), template_name(50), schema_name(50)), ADD INDEX ix_completedmigrationscripts_slot_scope (ProductName, QuenchSlot, template_name(50), schema_name(50))");
            return;
        }
        Exec($"DROP INDEX IX_CompletedMigrationScripts_Slot_Scope ON {RunOnceTable}; ALTER TABLE {RunOnceTable} DROP CONSTRAINT PK_CompletedMigrationScripts");
        Exec("DECLARE @s NVARCHAR(MAX); SELECT @s = N'ALTER TABLE SchemaSmith.CompletedMigrationScripts DROP CONSTRAINT ' + QUOTENAME(d.name) FROM sys.default_constraints d "
             + $"WHERE d.parent_object_id = OBJECT_ID(N'{RunOnceTable}') AND COL_NAME(d.parent_object_id, d.parent_column_id) = N'template_name'; EXEC (@s)");
        Exec($"ALTER TABLE {RunOnceTable} ALTER COLUMN template_name NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL");
        Exec($"ALTER TABLE {RunOnceTable} ADD DEFAULT '' FOR template_name; ALTER TABLE {RunOnceTable} ADD CONSTRAINT PK_CompletedMigrationScripts PRIMARY KEY CLUSTERED (ScriptPath, ProductName, QuenchSlot, template_name, schema_name); "
             + $"CREATE INDEX IX_CompletedMigrationScripts_Slot_Scope ON {RunOnceTable} (ProductName, QuenchSlot, template_name, schema_name)");
    }

    private static readonly (string, string) Kindled = ("ForceReKindle", "true");

    // Run then, the script could not be recorded beside the other template's and would run on every deploy.
    [Test]
    public void OnATableAnEarlierReleaseMade_TheScriptWaitsForADeployThatKindles()
    {
        if (IsPostgreSql) Assert.Pass("the table always kept such templates apart here");
        WriteTemplates(Product, ("Resume", "one", Script));
        Run();
        PutTheTableBackAsAnEarlierReleaseMadeIt();
        WriteTemplates(Product, ("Resume", "one", Script), ("Résumé", "two", Script));

        var unkindled = Run(settings: [("KindleTheForge", "false"), ("UpdateTables", "false")]);
        Assert.That(Ran(), Is.EqualTo(new[] { "one" }), unkindled.Describe());
        Assert.That(Warnings(unkindled).Count(l => l.Contains("KindleTheForge")), Is.EqualTo(1), unkindled.Describe());

        Run(settings: Kindled);
        Run();
        Assert.That(Ran(), Is.EqualTo(new[] { "one", "two" }));
    }

    // The way the changelog gives for a script that must not run: deploy the recorded template alone, then add the record.
    [Test]
    public void AScriptRecordedByHandBeforeItsTemplateIsDeployed_DoesNotRun()
    {
        if (IsPostgreSql) Assert.Pass("no script was skipped for another template's record here");
        WriteTemplates(Product, ("Resume", "one", Script));
        Run();
        PutTheTableBackAsAnEarlierReleaseMadeIt();
        WriteTemplates(Product, ("Resume", "one", Script), ("Résumé", "two", Script));

        Run(settings: [Kindled, ("Target:Templates:0", "Resume")]);
        Exec($"INSERT INTO {RunOnceTable} (ScriptPath, ProductName, QuenchSlot, template_name, schema_name) VALUES (N'{Script}', N'{Product}', 'Before', N'Résumé', '')");
        var deploy = Run();

        Assert.That(Warnings(deploy), Is.Empty);
        Assert.That(Ran(), Is.EqualTo(new[] { "one" }));
    }

    // The second product's deploy removed the first one's record as obsolete, and its script ran again.
    [Test]
    public void TheCleanUp_LeavesTheRecordsOfAnotherSpellingOfTheProduct()
    {
        WriteTemplates(Product, ("Main", "one", Script));
        Run();
        WriteTemplates(Respelled, ("Main", "other", "Migs/other.sql"));
        Run();
        WriteTemplates(Product, ("Main", "one", Script));
        Run();
        Assert.That(Ran(), Is.EqualTo(new[] { "one", "other" }), "the first product's script ran again");
    }

    [Test]
    public void TheCleanUp_LeavesTheRecordsOfAnotherTemplate_AndClearsItsOwn()
    {
        WriteTemplates(Product, ("Resume", "one", Script), ("Résumé", "other", "Migs/other.sql"));
        Run();
        Run();
        Run();
        Assert.That(Ran(), Is.EqualTo(new[] { "one", "other" }), "a script whose record the other template cleared ran again");

        WriteTemplates(Product, ("Resume", "third", "Migs/third.sql"), ("Résumé", "other", "Migs/other.sql"));
        Run();
        Assert.That(Count($"SELECT COUNT(*) FROM {RunOnceTable} WHERE {ProductColumn} = '{Product}'"), Is.EqualTo(2), "a template's own obsolete record is still removed");
    }
}
