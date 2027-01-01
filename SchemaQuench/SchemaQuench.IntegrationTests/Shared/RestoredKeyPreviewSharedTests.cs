// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A deploy that was killed left a foreign key off, and a row without a parent went in. The preview says what the next deploy
/// will do with that key, and the deploy does it.
/// </summary>
[NonParallelizable]
public abstract class RestoredKeyPreviewSharedTests : ObjectScriptDeployFixture
{
    protected const string Parent = "rkp_parent", Child = "rkp_child", Key = "fk_rkp";
    protected override string ProductName => "RestoredKeyPreviewProduct";

    protected abstract string ExtraTableJson { get; }
    protected abstract string Int { get; }
    protected abstract void PlantRecord(bool forDelivery);
    protected abstract void ForgetRecord();
    protected abstract string KeyCountSql { get; }

    private bool MySqlFamily => Platform.GetBasePlatform() == Platform.MySQL;

    [SetUp]
    [TearDown]
    public void Clean() => TransientRetry.Run(() =>
    {
        Exec($"DROP TABLE IF EXISTS {Child}");
        Exec($"DROP TABLE IF EXISTS {Parent}");
        ForgetRecord();
    });

    private void WriteTables(bool keyDeclared, string keyProperties = "", bool keepsUndeclaredKeys = true)
    {
        var keeps = keepsUndeclaredKeys ? "\"DropForeignKeysRemovedFromProduct\": false," : "";
        var primary = $$"""{ "Name": "{{(MySqlFamily ? "PRIMARY" : "pk_NAME")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }""";
        WriteFile("Tables", "parent.json", $$"""
            { {{ExtraTableJson}} "Name": "{{Parent}}", "Columns": [ { "Name": "id", "DataType": "{{Int}}", "Nullable": false } ],
              "Indexes": [ {{primary.Replace("NAME", Parent)}} ] }
            """);
        WriteFile("Tables", "child.json", $$"""
            { {{ExtraTableJson}} {{keeps}} "Name": "{{Child}}",
              "Columns": [ { "Name": "id", "DataType": "{{Int}}", "Nullable": false }, { "Name": "parent_id", "DataType": "{{Int}}", "Nullable": true } ],
              "Indexes": [ {{primary.Replace("NAME", Child)}} ]
              {{(keyDeclared ? $$""", "ForeignKeys": [ { "Name": "{{Key}}", "Columns": "parent_id", "RelatedTable": "{{Parent}}", "RelatedColumns": "id" {{keyProperties}} } ]""" : "")}} }
            """);
    }

    private void LeaveTheKeyOff(bool keyDeclared, bool orphan = true, bool forDelivery = false, string keyProperties = "", bool keepsUndeclaredKeys = true)
    {
        WritePackage("");
        WriteTables(keyDeclared: false);
        Deploy();
        Exec($"INSERT INTO {Parent} (id) VALUES (1)");
        Exec($"INSERT INTO {Child} (id, parent_id) VALUES (1, 1), (2, NULL)" + (orphan ? ", (50, 99)" : ""));
        PlantRecord(forDelivery);
        WriteTables(keyDeclared, keyProperties, keepsUndeclaredKeys);
    }

    private static string Log(DeployResult run) => run.Failure?.Error + " | " + string.Join(" | ", run.Log);
    private static string[] AboutTheRows(DeployResult run) => run.Log.Where(l => l.StartsWith("WARN") && l.Contains(Key) && l.Contains("no matching row")).ToArray();

    [Test]
    public void ARowThatBreaksIt_IsInThePreview_AndThePreviewSaysWhatTheDeployDoes([Values] bool keyDeclared)
    {
        LeaveTheKeyOff(keyDeclared);

        var preview = Deploy(whatIf: true);
        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Failure, Is.Null, Log(preview));
            Assert.That(AboutTheRows(preview), Has.Length.EqualTo(1), Log(preview));
            Assert.That(AboutTheRows(preview).FirstOrDefault()?.Contains("The deploy would fail"), Is.EqualTo(deploy.Failure != null), Log(preview) + "\n" + Log(deploy));
            Assert.That(preview.WouldFail(), deploy.Failure == null ? Is.Empty : Does.Match($"^foreignKey [^;]*{Child}[^;]*{Key}[^;]*: Stored rows have no matching row in [^;]*{Parent}[^;]*$"), "the summary says the same");
            // Nothing else holds a key the package does not declare, so MySQL and MariaDB put it back over the row.
            Assert.That(deploy.Failure != null, Is.EqualTo(keyDeclared || !MySqlFamily), Log(deploy));
        });
    }

    [Test]
    public void AKeyAnEarlierDeployPutBackOverTheRow_IsInThePreviewToo()
    {
        if (!MySqlFamily) Assert.Ignore("Only MySQL and MariaDB put a key back without checking the rows.");
        LeaveTheKeyOff(keyDeclared: true);
        Exec("SET SESSION foreign_key_checks = 0");
        Exec($"ALTER TABLE {Child} ADD CONSTRAINT {Key} FOREIGN KEY (parent_id) REFERENCES {Parent} (id)");
        Exec("SET SESSION foreign_key_checks = 1");
        Exec($"UPDATE SchemaSmith_RebuildSetAsideForeignKeys SET PutBack = 2 WHERE KeyName = '{Key}'");

        var preview = Deploy(whatIf: true);
        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(AboutTheRows(preview), Has.Length.EqualTo(1).And.Some.Contains("The deploy would fail"), Log(preview));
            Assert.That(preview.WouldFail(), Does.Match($"^foreignKey {Child}.{Key}: Stored rows have no matching row in [^;]*{Parent}$"));
            Assert.That(deploy.Failure, Is.Not.Null, Log(deploy));
        });
    }

    [Test]
    public void TheWarning_GivesAQueryThatFindsTheRow()
    {
        LeaveTheKeyOff(keyDeclared: true);

        var preview = Deploy(whatIf: true);

        var query = System.Text.RegularExpressions.Regex.Match(AboutTheRows(preview).FirstOrDefault() ?? "", "To find them: (SELECT .*?);").Groups[1].Value;
        Assert.That(query, Is.Not.Empty, Log(preview));
        Assert.That(Scalar(query), Is.EqualTo(50), "the row's id");
    }

    [Test]
    public void WithoutSuchARow_NothingIsSaid_AndTheKeyComesBack([Values] bool keyDeclared)
    {
        LeaveTheKeyOff(keyDeclared, orphan: false);

        var preview = Deploy(whatIf: true);
        Assert.That(Count(KeyCountSql), Is.Zero, "setup: the preview changes nothing");
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(preview.Log, Has.Some.Contains(Key), Log(preview));
            Assert.That(AboutTheRows(preview), Is.Empty, Log(preview));
            Assert.That(preview.WouldFail(), Is.Empty);
            Assert.That(deploy.Failure, Is.Null, Log(deploy));
            Assert.That(Count(KeyCountSql), Is.EqualTo(1));
        });
    }

    [Test]
    public void AKeyTheDeployGivesUp_IsNotSaidToFailIt()
    {
        LeaveTheKeyOff(keyDeclared: false, keepsUndeclaredKeys: false);

        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(deploy.Failure, Is.Null, Log(deploy));
            Assert.That(Count(KeyCountSql), Is.Zero);
            Assert.That(AboutTheRows(preview), Has.None.Contains("The deploy would fail"), Log(preview));
            if (!MySqlFamily) Assert.That(preview.Log, Has.None.Contains("Restoring foreign key"), Log(preview));
        });
    }

    [Test]
    public void AKeyTakenOffForTheTableData_ComesBackOverTheRow_AndThePreviewSaysSo()
    {
        if (MySqlFamily) Assert.Ignore("MySQL and MariaDB take no key off for the table data.");
        LeaveTheKeyOff(keyDeclared: false, forDelivery: true);

        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(AboutTheRows(preview), Has.Length.EqualTo(1).And.None.Contains("The deploy would fail"), Log(preview));
            Assert.That(preview.WouldFail(), Is.Empty);
            Assert.That(deploy.Failure, Is.Null, Log(deploy));
            Assert.That(Count(KeyCountSql), Is.EqualTo(1));
        });
    }

    [Test]
    public void AKeyDeclaredAsNotValidated_IsNotWarnedAbout()
    {
        if (MySqlFamily) Assert.Ignore("MySQL and MariaDB have no such property.");
        LeaveTheKeyOff(keyDeclared: true, keyProperties: """, "Validated": false""");

        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(AboutTheRows(preview), Is.Empty, Log(preview));
            Assert.That(deploy.Failure, Is.Null, Log(deploy));
        });
    }
}
