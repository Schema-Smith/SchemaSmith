// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// After an online change the stored rows refuse: the next deploy of the same package fails again and a drift check reports
/// it, no temporary object is left on the table, and the message names the object the package declares.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class RefusedOnlineChangeTests : ObjectScriptDeployFixture
{
    private const string Folders = """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""";
    private const string IndexOnly = ", \"IndexOnlyTableQuenches\": true";
    private static readonly Dictionary<string, string> Online = new() { ["OnlineApply"] = "Prefer" };

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "RefusedOnlineProduct";

    [SetUp]
    [TearDown]
    public void DropThem()
    {
        Exec("DROP TABLE IF EXISTS public.roc_t, public.roc_p");
        Exec("""DELETE FROM "SchemaSmith"."PendingIndexSwaps" WHERE "TableName" LIKE 'roc\_%'""");
        Exec("""DELETE FROM "SchemaSmith"."ExpressionMap" WHERE "ObjectTable" LIKE 'roc\_%'""");
    }

    private void Package(bool indexOnly = false)
    {
        if (indexOnly) WritePackageWith(IndexOnly, Folders, "Between");
        else WritePackage(Folders, "Between");
    }

    private void Table(string extras, string vExtras = "") => WriteFile("Tables", "roc_t.json", $$"""
        { "Name": "roc_t",
          "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "v", "DataType": "INT", "Nullable": true{{vExtras}} }, { "Name": "w", "DataType": "INT", "Nullable": true } ]{{extras}} }
        """);

    private void ParentTable() => WriteFile("Tables", "roc_p.json", """
        { "Name": "roc_p", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
          "Indexes": [ { "Name": "roc_p_pkey", "PrimaryKey": true, "IndexColumns": "id" } ] }
        """);

    private static string Index(string rest) => $$""", "Indexes": [ { "Name": "ux_roc", "Unique": true, {{rest}} } ]""";
    private static string PrimaryKey(string column) => $$""", "Indexes": [ { "Name": "pk_roc", "PrimaryKey": true, "IndexColumns": "{{column}}" } ]""";

    private string IndexDefinition(string index) => Scalar($"SELECT pg_get_indexdef(to_regclass('public.{index}'))")?.ToString() ?? "";
    private string IndexesOnTheTable() => Scalar("SELECT string_agg(indexname, ',' ORDER BY indexname) FROM pg_indexes WHERE tablename = 'roc_t'")?.ToString() ?? "";
    private string Validated(string name) =>
        Scalar($"SELECT convalidated::text FROM pg_constraint WHERE conrelid = 'public.roc_t'::regclass AND conname = '{name}'")?.ToString() ?? "<missing>";

    private static string Said(DeployResult run) => string.Join(" | ", run.Log) + " | " + run.Failure;

    [TestCase("\"IndexColumns\": \"w\", \"FilterExpression\": \"v > 10\"", "\"IndexColumns\": \"w\", \"FilterExpression\": \"v > 0\"", "WHERE (v > 10)", TestName = "AnIndexOnlyTemplate_AChangedFilterTheRowsBreak_FailsEveryTime_AndIsDrift")]
    [TestCase("\"IndexColumns\": \"(w + id)\"", "\"IndexColumns\": \"(w + 0)\"", "(w + id)", TestName = "AnIndexOnlyTemplate_AChangedExpressionKeyTheRowsBreak_FailsEveryTime_AndIsDrift")]
    public void AnIndexOnlyTemplate_AChangedUniqueIndexTheRowsBreak(string first, string second, string liveStays)
    {
        Package();
        Table(Index(first));
        Deploy();
        Exec("INSERT INTO public.roc_t (id, v, w) VALUES (1, 5, 1), (2, 5, 1)");
        Package(indexOnly: true);
        Table(Index(second));

        var refused = Deploy(expectSuccess: false, settings: Online);
        var again = Deploy(expectSuccess: false, settings: Online);
        var drift = RunDrift(settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure, Is.Not.Null, "two rows share w: " + Said(refused));
            Assert.That(again.Failure, Is.Not.Null, "the rows still break it, so the same package fails again: " + Said(again));
            Assert.That(drift.ExitCode, Is.EqualTo(5), "the live index is not the declared one: " + string.Join(" | ", drift.Log));
            Assert.That(IndexDefinition("ux_roc"), Does.Contain(liveStays));
            Assert.That(Said(refused), Does.Contain("could not create unique index \"public.roc_t.ux_roc\""), "the message names the declared index");
        });
    }

    [Test]
    public void AnIndexOnlyTemplate_AChangedFilterTheRowsFit_IsRecorded_AndTheNextDeployChangesNothing()
    {
        Package();
        Table(Index("\"IndexColumns\": \"w\", \"FilterExpression\": \"v > 10\""));
        Deploy();
        Exec("INSERT INTO public.roc_t (id, v, w) VALUES (1, 5, 1), (2, 5, 2)");
        Package(indexOnly: true);
        Table(Index("\"IndexColumns\": \"w\", \"FilterExpression\": \"v IN (5, 6)\""));

        Deploy(settings: Online);
        var recorded = Scalar("""SELECT "AuthoredText" FROM "SchemaSmith"."ExpressionMap" WHERE "ObjectTable" = 'roc_t' AND "ObjectName" = 'ux_roc' AND "Slot" = 'filter'""")?.ToString();
        var again = Deploy(settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(recorded, Is.EqualTo("v IN (5, 6)"));
            Assert.That(again.Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectName.Contains("ux_roc")), "nothing to change: " + Said(again));
        });
    }

    // The new key's index builds; attaching it as the primary key makes v NOT NULL, which the stored null refuses.
    [TestCase(true)]
    [TestCase(false)]
    public void AnIndexOnlyTemplate_AKeyWhoseAttachIsRefused_LeavesNoIndexBehind(bool replacesAKey)
    {
        Package();
        Table(replacesAKey ? PrimaryKey("id") : "");
        Deploy();
        Exec("INSERT INTO public.roc_t (id, v) VALUES (1, 5), (2, NULL)");
        Package(indexOnly: true);
        Table(PrimaryKey("v"));

        var refused = Deploy(expectSuccess: false, settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure, Is.Not.Null, "v holds a null: " + Said(refused));
            Assert.That(IndexesOnTheTable(), Is.EqualTo(replacesAKey ? "pk_roc" : ""), "only what was there before");
            Assert.That(() => Exec("INSERT INTO public.roc_t (id, v) VALUES (3, 5)"), Throws.Nothing, "a row the table took before the deploy");
        });
    }

    // What a run killed between the build and the attach leaves: valid, unique, and refusing rows the key in force allows.
    [Test]
    public void ATemporaryIndexAStoppedRunLeft_IsDrift_AndTheNextDeployRemovesIt([Values] bool indexOnly, [Values] bool online)
    {
        var settings = online ? Online : null;
        Package();
        Table(PrimaryKey("id"));
        Deploy();
        Exec("DO $$ BEGIN EXECUTE 'CREATE UNIQUE INDEX ss_swap_' || left(md5('public.roc_t.pk_roc'), 16) || ' ON public.roc_t (v)'; END $$");
        Exec("CREATE UNIQUE INDEX ss_swap_0123456789abcdef ON public.roc_t (w)");
        Package(indexOnly);
        Table(PrimaryKey("id"));

        var before = RunDrift(settings: settings);
        Deploy(settings: settings);
        var after = RunDrift(settings: settings);

        Assert.Multiple(() =>
        {
            Assert.That(before.ExitCode, Is.EqualTo(5), "it changes what the table accepts, so a drift check must not say clean: " + string.Join(" | ", before.Log));
            Assert.That(IndexesOnTheTable(), Is.EqualTo("pk_roc,ss_swap_0123456789abcdef"), "only the one made for an index of this table goes");
            Assert.That(after.ExitCode, Is.Zero, string.Join(" | ", after.Log));
        });
    }

    // The same for a check or foreign key, which a run can leave validated as well as NOT VALID.
    [Test]
    public void ATemporaryConstraintAStoppedRunLeft_IsDrift_AndTheNextDeployRemovesIt([Values("check", "foreign key")] string kind, [Values] bool validated)
    {
        Package();
        WriteNew(kind);
        Deploy();
        Exec("INSERT INTO public.roc_p VALUES (50)");
        var (prefix, body) = kind == "check" ? ("ss_swapc_", "CHECK (v > 20)") : ("ss_swapf_", "FOREIGN KEY (w) REFERENCES public.roc_p (id)");
        Exec($"DO $$ BEGIN EXECUTE 'ALTER TABLE public.roc_t ADD CONSTRAINT {prefix}' || left(md5('public.roc_t.{NameOf(kind)}'), 16) || ' {body}{(validated ? "" : " NOT VALID")}'; END $$");
        long Left() => Count("SELECT COUNT(*) FROM pg_constraint WHERE conrelid = 'public.roc_t'::regclass AND conname LIKE 'ss\\_swap%'");
        var there = Left();
        // Without the drops of what the package does not declare, which would take it away as any other.
        var settings = new Dictionary<string, string> { ["DropCheckConstraintsRemovedFromProduct"] = "false", ["DropForeignKeysRemovedFromProduct"] = "false" };

        var before = RunDrift(settings: settings);
        Deploy(settings: settings);
        var after = RunDrift(settings: settings);

        Assert.Multiple(() =>
        {
            Assert.That(there, Is.EqualTo(1));
            Assert.That(before.ExitCode, Is.EqualTo(5), string.Join(" | ", before.Log));
            Assert.That(Left(), Is.Zero);
            Assert.That(Validated(NameOf(kind)), Is.EqualTo("true"), "the declared one stays");
            Assert.That(after.ExitCode, Is.Zero, string.Join(" | ", after.Log));
        });
    }

    private void WriteNew(string kind, string validated = "")
    {
        ParentTable();
        switch (kind)
        {
            case "check": Table($$""", "CheckConstraints": [ { "Name": "ck_roc", "Expression": "v > 10"{{validated}} } ]"""); break;
            case "column check": Table("", ", \"CheckExpression\": \"v > 10\""); break;
            case "foreign key": Table($$""", "ForeignKeys": [ { "Name": "fk_roc", "Columns": "v", "RelatedTable": "roc_p", "RelatedColumns": "id"{{validated}} } ]"""); break;
        }
    }

    private static string NameOf(string kind) => kind switch { "check" => "ck_roc", "column check" => "CK_roc_t_v", _ => "fk_roc" };

    private void ATableWithARowThatBreaksIt()
    {
        Package();
        ParentTable();
        Table("");
        Deploy();
        Exec("INSERT INTO public.roc_t (id, v) VALUES (1, 5)");
    }

    [Test]
    public void ANewConstraintTheRowsBreak_FailsEveryDeploy_AndIsDrift_UntilTheRowsAreRight([Values("check", "column check", "foreign key")] string kind, [Values] bool onlineAfterwards)
    {
        var settings = onlineAfterwards ? Online : null;
        var name = NameOf(kind);
        ATableWithARowThatBreaksIt();
        WriteNew(kind);

        var refused = Deploy(expectSuccess: false, settings: Online);
        var stands = Validated(name);
        var drift = RunDrift(settings: settings);
        var again = Deploy(expectSuccess: false, settings: settings);
        var third = Deploy(expectSuccess: false, settings: settings);
        var stillStands = Validated(name);
        Exec("INSERT INTO public.roc_p VALUES (50); UPDATE public.roc_t SET v = 50");
        Deploy(settings: settings);
        var mended = Validated(name);
        var after = Deploy(settings: settings);
        var clean = RunDrift(settings: settings);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure, Is.Not.Null, Said(refused));
            Assert.That(stands, Is.EqualTo("false"), "it stays, so new rows are checked");
            Assert.That(drift.ExitCode, Is.EqualTo(5), "stored rows still break it: " + string.Join(" | ", drift.Log));
            Assert.That(again.Failure, Is.Not.Null, "and so does the next deploy: " + Said(again));
            Assert.That(third.Failure, Is.Not.Null, "and the one after it: " + Said(third));
            Assert.That(Said(again), Does.Contain(name));
            Assert.That(stillStands, Is.EqualTo("false"));
            Assert.That(mended, Is.EqualTo("true"), "with the rows right, the deploy validates it");
            Assert.That(after.Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectName.Contains(name)), "and the next changes nothing: " + Said(after));
            Assert.That(clean.ExitCode, Is.Zero, string.Join(" | ", clean.Log));
        });
    }

    [Test]
    public void AConstraintSomeoneLeftNotValid_IsLeftAlone([Values("check", "foreign key")] string kind, [Values] bool online)
    {
        ATableWithARowThatBreaksIt();
        WriteNew(kind);
        Exec(kind == "check"
            ? "ALTER TABLE public.roc_t ADD CONSTRAINT ck_roc CHECK (v > 10) NOT VALID"
            : "ALTER TABLE public.roc_t ADD CONSTRAINT fk_roc FOREIGN KEY (v) REFERENCES public.roc_p (id) NOT VALID");

        Deploy(settings: online ? Online : null);

        Assert.That(Validated(NameOf(kind)), Is.EqualTo("false"), "the package does not say Validated, so the live state is not managed");
    }

    [Test]
    public void ARefusedConstraintDeclaredNotValidated_IsNoDifferenceAnyMore([Values("check", "foreign key")] string kind)
    {
        ATableWithARowThatBreaksIt();
        WriteNew(kind);
        Deploy(expectSuccess: false, settings: Online);

        WriteNew(kind, ", \"Validated\": false");
        Deploy(settings: Online);
        var drift = RunDrift(settings: Online);
        WriteNew(kind);
        var withoutIt = Deploy(settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(drift.ExitCode, Is.Zero, string.Join(" | ", drift.Log));
            Assert.That(Validated(NameOf(kind)), Is.EqualTo("false"));
            Assert.That(withoutIt.Failure, Is.Null, "the package took it as NOT VALID, so it is no unfinished step any more");
        });
    }

    [Test]
    public void AChangedCheckTheRowsBreak_IsReportedByItsOwnName()
    {
        Package();
        Table(""", "CheckConstraints": [ { "Name": "ck_roc", "Expression": "v > 0" } ]""");
        Deploy();
        Exec("INSERT INTO public.roc_t (id, v) VALUES (1, 5)");
        Table(""", "CheckConstraints": [ { "Name": "ck_roc", "Expression": "v > 10" } ]""");

        var refused = Deploy(expectSuccess: false, settings: Online);

        Assert.That(Said(refused), Does.Contain("check constraint \"public.roc_t.ck_roc\"").And.Not.Contains("ss_swapc_"));
    }
}
