// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

#nullable enable
using System;
using System.IO;

namespace SchemaQuench.IntegrationTests.Shared;

// Main declares a table of its own in a tenant's schema, so its drop pass looks at every table there. A schema template that no
// longer finds the tenant had its tables dropped by that pass, with their rows, although the package still declares them.
public abstract class SchemaTemplateSharingADatabaseSharedTests : TemplatesSharingADatabaseSharedTests
{
    protected abstract string OwnSchema { get; }

    private string[] _schemas = [];
    private bool _required;
    private bool _declaresTheTable;

    [SetUp]
    public void TwoTenants()
    {
        _schemas = [];
        _required = false;
        _declaresTheTable = true;
        Exec(Db, "CREATE SCHEMA tn1");
        Exec(Db, "CREATE SCHEMA tn2");
    }

    protected override void WriteMore(string template, string templateFolder)
    {
        void Write(string schema, string table) =>
            File.WriteAllText(Path.Join(templateFolder, "Tables", $"{table}.json"), TableJson(table).Replace(OwnSchema, schema));

        if (_schemas.Length == 0) return;
        if (template == "Main") Write("tn1", "p_m");
        if (template != "Schemas") return;
        Write("{{SchemaName}}", _declaresTheTable ? "p_t" : "p_u");
        File.WriteAllText(Path.Join(templateFolder, "Template.json"),
            $$"""
            { "Name": "Schemas", "DatabaseIdentificationScript": "{{IdentificationScript}}", "RequireAtLeastOneTarget": {{(_required ? "true" : "false")}},
              "SchemaIdentificationScript": "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME IN ('{{string.Join("', '", _schemas)}}')", "ScriptFolders": [] }
            """);
    }

    private void DeploySchemas(string version, string first, params string[] schemas)
    {
        _schemas = schemas;
        (string, string[])[] layout = first == "Main" ? [("Main", ["p_a"]), ("Schemas", [])] : [("Schemas", []), ("Main", ["p_a"])];
        Deploy(version, layout);
    }

    private bool IsThere(string schema, string table) => Convert.ToInt32(Scalar(Db,
        $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{schema}' AND TABLE_NAME = '{table}'")) == 1;

    private int RowsIn(string schema) => IsThere(schema, "p_t") ? Convert.ToInt32(Scalar(Db, $"SELECT COUNT(*) FROM {schema}.p_t")) : -1;

    private void DeployBothTenants(string first)
    {
        DeploySchemas("v1", first, "tn1", "tn2");
        foreach (var schema in new[] { "tn1", "tn2" }) Exec(Db, $"INSERT INTO {schema}.p_t (id, code) VALUES (1, 'keep me')");
    }

    [TestCase("Main")]
    [TestCase("Schemas")]
    public void ASchemaTemplateThatFindsNoSchema_KeepsItsRows_AndTheRunNamesTheTable(string first)
    {
        DeployBothTenants(first);

        SettingsOn("WhatIfONLY");
        DeploySchemas("v2", first, "gone");
        Assert.That(WarningsNaming("Template Schemas"), Has.Count.EqualTo(1).And.All.Contains("tn1").And.All.Contains("p_t"), "the preview says it too");
        SettingsOn();
        DeploySchemas("v2", first, "gone");

        Assert.Multiple(() =>
        {
            Assert.That((RowsIn("tn1"), RowsIn("tn2")), Is.EqualTo((1, 1)));
            Assert.That(WarningsNaming("Template Schemas"), Has.Count.EqualTo(1).And.All.Contains("it matched no schema").And.All.Contains("tn1").And.All.Not.Contains("tn2"),
                "Main declares nothing in tn2, so nothing would have gone there");
        });

        _declaresTheTable = false;
        DeploySchemas("v3", first, "gone");
        Assert.That((IsThere("tn1", "p_t"), WarningsNaming("Template Schemas").Count), Is.EqualTo((false, 0)), "its file is out of the package");
    }

    // The rows of the common table are in no tenant's table yet.
    [Test]
    public void ATableThatMovedIntoASchemaTemplate_KeepsItsOldCopy_AndTheRunNamesIt()
    {
        Deploy("v1", ("Main", ["p_a", "p_t"]));
        AddRow("p_t");

        DeploySchemas("v2", "Main", "tn1", "tn2");

        Assert.Multiple(() =>
        {
            Assert.That(Rows("p_t"), Is.EqualTo(1));
            Assert.That(RowsIn("tn1"), Is.EqualTo(0), "the tenant's own table");
            Assert.That(WarningsNaming("Template Schemas"), Has.Count.EqualTo(1).And.All.Contains(OwnSchema).And.All.Contains("by hand"));
        });
    }

    [Test]
    public void ARequiredSchemaTemplateThatFindsNoSchema_FailsTheRun_AndKeepsItsRows()
    {
        DeployBothTenants("Main");
        _required = true;
        ExpectExit(2);

        DeploySchemas("v2", "Main", "gone");

        Assert.That(RowsIn("tn1"), Is.EqualTo(1));
    }

    [TestCase("Main")]
    [TestCase("Schemas")]
    public void ASchemaTemplateThatNoLongerFindsOneSchema_KeepsItsRowsThere_UntilTheTableIsDroppedByHand(string first)
    {
        DeployBothTenants(first);

        SettingsOn("WhatIfONLY");
        DeploySchemas("v2", first, "tn2");
        Assert.That(WarningsNaming("Template Schemas"), Has.Count.EqualTo(1).And.All.Contains("tn1").And.All.Contains("p_t"), "the preview says it too");
        SettingsOn();
        DeploySchemas("v2", first, "tn2");

        Assert.Multiple(() =>
        {
            Assert.That((RowsIn("tn1"), RowsIn("tn2")), Is.EqualTo((1, 1)));
            Assert.That(WarningsNaming("Template Schemas"), Has.Count.EqualTo(1).And.All.Contains("tn1").And.All.Contains("by hand").And.All.Not.Contains("tn2"));
        });

        Exec(Db, "DROP TABLE tn1.p_t");
        DeploySchemas("v2", first, "tn2");
        Assert.That((IsThere("tn1", "p_t"), WarningsNaming("Template Schemas").Count), Is.EqualTo((false, 0)), "what the warning says to do");
    }
}
