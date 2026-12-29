// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class KeepOldConstraintTests : KeepOldConstraintSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "KeepOldConstraintProduct";

    protected override string PrimaryKeyName(string table) => $"{table}_pkey";
    protected override int ForeignKeyTests => base.ForeignKeyTests + 2;
    protected override string PreviewedReplace => $"DROP CONSTRAINT \"{Check}\", ADD CONSTRAINT \"{Check}\"";
    protected override string TableIdentityJson(string name) => $"\"Name\": \"{name}\"";
    protected override string Qualified(string name) => $"public.{name}";
    protected override string Audited(string table, string name) => $"public.{table}.{name}";
    protected override long CheckCount(string table, string check) =>
        Count($"SELECT COUNT(*) FROM pg_constraint WHERE conrelid = 'public.{table}'::regclass AND conname = '{check}' AND contype = 'c'");
    protected override long IndexCount(string table, string index) =>
        Count($"SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = '{table}' AND indexname = '{index}'");
    protected override long KeyIsValidated(string table, string key) =>
        Count($"SELECT COUNT(*) FROM pg_constraint WHERE conrelid = 'public.{table}'::regclass AND conname = '{key}' AND contype = 'f' AND convalidated");
    protected override long KeysSetAside() => Count("SELECT COUNT(*) FROM \"SchemaSmith\".\"RebuildSetAsideForeignKeys\"");
    // Online, the declared key is added NOT VALID and validated after the keys step, when the old one is already gone.
    [TestCase(50, true)]
    [TestCase(77, false)]
    public void AChangedForeignKeyTakenOffForTheRows_IsValidatedAfterwardsWhenOnline(int pid, bool fits)
    {
        ADeployedKeyAndAParentRow();
        WriteChildThatDelivers($"[ {{ \"id\": 1, \"pid\": {pid} }} ]");

        var run = Deploy(expectSuccess: fits, deliverData: true, settings: new System.Collections.Generic.Dictionary<string, string> { ["OnlineApply"] = "Prefer" });

        Assert.Multiple(() =>
        {
            Assert.That(KeyIsValidated(Child, Key), Is.EqualTo(fits ? 1 : 0), string.Join(" | ", run.Log));
            Assert.That(RefusesChild(90, 1), Is.True, "the declared key is in force");
            Assert.That(RefusesChild(91, 50), Is.False, "and takes a k");
            Assert.That(run.Failure, fits ? Is.Null : Is.Not.Null);
            Assert.That(KeysSetAside(), Is.Zero, "nothing stays recorded");
        });
    }

    // PostgreSQL stores 63 bytes of the name, and the key is looked for by what is stored.
    [Test]
    public void AChangedForeignKeyOfATableWithALongName_TakesTheRowsThePackageDelivers()
    {
        var child = "kot_long_" + new string('x', 60);
        var stored = child[..63];
        void Write(string relatedColumn, string delivery = "") => WriteFile("Tables", "kot_long.json", $$"""
            { {{TableIdentityJson(child)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "pk_kot_long", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "fk_kot_long", "Columns": "pid", {{RelatedTableJson(Parent)}}, "RelatedColumns": "{{relatedColumn}}" } ]{{delivery}} }
            """);
        try
        {
            WritePackage("");
            WriteFile("Tables", Parent + ".json", $$"""
                { {{TableIdentityJson(Parent)}},
                  "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "k", "DataType": "INT", "Nullable": false } ],
                  "Indexes": [ { "Name": "pk_{{Parent}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }, { "Name": "ux_{{Parent}}_k", "Unique": true, "UniqueConstraint": true, "IndexColumns": "k" } ] }
                """);
            Write("id");
            Deploy();
            Exec($"INSERT INTO {Qualified(Parent)} (id, k) VALUES (1, 50)");
            Write("k", """, "DataDelivery": { "ContentFile": "child.tabledata", "MergeType": "Insert" }""");
            WriteFile("", "child.tabledata", """[ { "id": 1, "pid": 50 } ]""");

            var run = Deploy(expectSuccess: false, deliverData: true);

            Assert.That(run.Failure?.Error, Is.Null);
            Assert.That(Count($"SELECT COUNT(*) FROM public.{stored} WHERE pid = 50"), Is.EqualTo(1), "the row is delivered");
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS public.{stored}; DROP TABLE IF EXISTS public.{Parent}");
        }
    }

    protected override string ReAddKeyUnvalidatedSql() =>
        $"ALTER TABLE public.{Child} DROP CONSTRAINT {Key}; ALTER TABLE public.{Child} ADD CONSTRAINT {Key} FOREIGN KEY (pid) REFERENCES public.{Parent} (id) NOT VALID;";
    protected override void LeaveKeyTakenOffByAStoppedDeploy() => Exec($"""
        INSERT INTO "SchemaSmith"."RebuildSetAsideForeignKeys" ("ChildSchema", "ChildTable", "KeyName", "ParentSchema", "ParentTable", "ChildColumnNames", "ReferencedColumnNames",
                                                                "DeleteAction", "UpdateAction", "MatchType", "IsDeferrable", "InitiallyDeferred", "WasTrusted", "Declared", "ForDelivery")
          VALUES ('public', '{Child}', '{Key}', 'public', '{Parent}', '["pid"]', '["id"]', 'NO ACTION', 'NO ACTION', 'SIMPLE', FALSE, FALSE, TRUE, TRUE, TRUE);
        ALTER TABLE public.{Child} DROP CONSTRAINT {Key};
        """);
    protected override string DropIndexSql(string table, string index) => $"DROP INDEX public.{index}";
    protected override long ForeignKeyCount(string table, string key) =>
        Count($"SELECT COUNT(*) FROM pg_constraint WHERE conrelid = 'public.{table}'::regclass AND conname = '{key}' AND contype = 'f'");

    [Test]
    public void AChangedForeignKey_IsPreviewedAsDroppedAndAddedAgain()
    {
        WritePackage("");
        WriteFile("Tables", Parent + ".json", $$"""
            { {{TableIdentityJson(Parent)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "pk_{{Parent}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        void WriteChildWith(string deleteAction) => WriteFile("Tables", Child + ".json", $$"""
            { {{TableIdentityJson(Child)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "pk_{{Child}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "{{Key}}", "Columns": "pid", {{RelatedTableJson(Parent)}}, "RelatedColumns": "id"{{deleteAction}} } ] }
            """);
        WriteChildWith("");
        Deploy();
        WriteChildWith(""", "DeleteAction": "CASCADE" """);

        var log = string.Join("\n", Deploy(whatIf: true).Log);

        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Match($@"ADD CONSTRAINT ""?{Key}""? FOREIGN KEY.*ON DELETE CASCADE"), "the preview prints the key's ADD");
            Assert.That(log, Does.Not.Match($"{Key}.* no longer in product"));
            Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "the preview changes nothing");
        });
    }
}
