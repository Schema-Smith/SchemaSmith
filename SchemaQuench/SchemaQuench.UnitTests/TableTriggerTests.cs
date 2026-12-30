// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.UnitTests;

public class TableTriggerTests
{
    [TestCase(Platform.SqlServer, "CREATE TRIGGER trg ON t AFTER INSERT AS SELECT 1", "dbo.t.trg")]
    [TestCase(Platform.SqlServer, "CREATE OR ALTER TRIGGER [sales].[my ]] trg] ON [sales].[t 1] AFTER INSERT AS SELECT 1", "sales.t 1.my ] trg")]
    [TestCase(Platform.SqlServer, "CREATE TRIGGER trg ON sales.t AFTER INSERT AS SELECT 1", "sales.t.trg")]
    [TestCase(Platform.SqlServer, "IF OBJECT_ID('dbo.trg') IS NULL EXEC('CREATE TRIGGER dbo.trg ON dbo.t AFTER INSERT AS SELECT 1')", "dbo.t.trg")]
    [TestCase(Platform.PostgreSQL, "CREATE TRIGGER trg BEFORE UPDATE ON sales.t FOR EACH ROW EXECUTE FUNCTION f()", "sales.t.trg")]
    [TestCase(Platform.PostgreSQL, "CREATE RULE r AS ON DELETE TO t DO INSTEAD NOTHING", "public.t.r")]
    [TestCase(Platform.MySQL, "CREATE DEFINER=`a`@`%` TRIGGER `my trg` BEFORE INSERT ON `t` FOR EACH ROW SET NEW.a = 1", ".t.my trg")]
    [TestCase(Platform.MySQL, "CREATE TRIGGER shop.trg BEFORE INSERT ON shop.t FOR EACH ROW SET NEW.a = 1", ".t.trg")]
    [TestCase(Platform.MariaDb, "CREATE OR REPLACE TRIGGER IF NOT EXISTS trg BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1", ".t.trg")]
    public void AScriptsTriggerIsFoundWithItsTable(Platform platform, string script, string expected) =>
        Assert.That(TableTrigger.CreatedBy(Script(platform, script), platform).Select(t => $"{t.Schema}.{t.Table}.{t.Name}"), Is.EqualTo(new[] { expected }));

    [TestCase(Platform.SqlServer, "/* CREATE TRIGGER trg ON t AFTER INSERT AS SELECT 1 */ SELECT 1")]
    [TestCase(Platform.SqlServer, "ALTER TRIGGER trg ON t AFTER INSERT AS SELECT 1")]
    [TestCase(Platform.PostgreSQL, "-- CREATE TRIGGER trg BEFORE UPDATE ON t FOR EACH ROW EXECUTE FUNCTION f()\nSELECT 1")]
    [TestCase(Platform.PostgreSQL, "CREATE PUBLICATION p FOR TABLE t")]
    [TestCase(Platform.MySQL, "# CREATE TRIGGER trg BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1\nSELECT 1")]
    public void AScriptThatCreatesNone_GivesNone(Platform platform, string script) =>
        Assert.That(TableTrigger.CreatedBy(Script(platform, script), platform), Is.Empty);

    private const string Pg = "CREATE TRIGGER trg BEFORE UPDATE ON t FOR EACH ROW EXECUTE FUNCTION f();";
    private const string Function = "FUNCTION f() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN INSERT INTO log VALUES (1); RETURN NEW; END $$;";
    private const string My = "CREATE TRIGGER trg BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1;";
    private const string Ms = "CREATE TRIGGER dbo.trg ON dbo.t AFTER INSERT AS INSERT INTO log VALUES (1)";

    [TestCase(Platform.PostgreSQL, Pg)]
    [TestCase(Platform.PostgreSQL, "CREATE RULE r AS ON DELETE TO t DO INSTEAD NOTHING;")]
    [TestCase(Platform.PostgreSQL, "DROP TRIGGER IF EXISTS trg ON t;\n" + Pg)]
    [TestCase(Platform.PostgreSQL, "DROP RULE IF EXISTS r ON t; CREATE RULE r AS ON DELETE TO t DO INSTEAD NOTHING;")]
    [TestCase(Platform.PostgreSQL, "SET search_path = public;\n-- a note\n" + Pg)]
    [TestCase(Platform.PostgreSQL, "CREATE OR REPLACE " + Function + "\n" + Pg)]
    [TestCase(Platform.MySQL, "DROP TRIGGER IF EXISTS trg;\n" + My)]
    [TestCase(Platform.SqlServer, "SET ANSI_NULLS ON\nGO\nIF OBJECT_ID('dbo.trg', 'TR') IS NOT NULL DROP TRIGGER dbo.trg\nGO\n" + Ms)]
    [TestCase(Platform.SqlServer, "CREATE OR ALTER FUNCTION dbo.f() RETURNS INT AS BEGIN RETURN 1 END\nGO\n" + Ms)]
    public void AScriptThatOnlyCreatesItsTrigger_CanRunAgain(Platform platform, string script) =>
        Assert.That(TableTrigger.CanRunAgain(Script(platform, script), platform), Is.True);

    [TestCase(Platform.PostgreSQL, Pg + "\nINSERT INTO log VALUES (1);")]
    [TestCase(Platform.PostgreSQL, "CREATE " + Function + "\n" + Pg)]
    [TestCase(Platform.PostgreSQL, Pg + "\nCREATE TRIGGER other BEFORE UPDATE ON u FOR EACH ROW EXECUTE FUNCTION f();")]
    [TestCase(Platform.PostgreSQL, "DO $$ BEGIN " + Pg + " END $$;")]
    [TestCase(Platform.MySQL, "UPDATE t SET a = a + 1;\n" + My)]
    [TestCase(Platform.SqlServer, Ms + "\nGO\nDELETE FROM dbo.t")]
    [TestCase(Platform.SqlServer, "DROP TABLE dbo.u\nGO\n" + Ms)]
    [TestCase(Platform.SqlServer, "SELECT 1")]
    public void AScriptThatDoesMore_CannotRunAgain(Platform platform, string script) =>
        Assert.That(TableTrigger.CanRunAgain(Script(platform, script), platform), Is.False);

    [TestCase(Platform.SqlServer, "[Sales].[T ]] 1]", "sales", "t ] 1", true)]
    [TestCase(Platform.SqlServer, "[dbo].[t ] 1]", "sales", "t ] 1", false)]
    [TestCase(Platform.PostgreSQL, "sales.t", "sales", "t", true)]
    [TestCase(Platform.PostgreSQL, "sales.T", "sales", "t", false)]
    [TestCase(Platform.MySQL, "T", null, "t", true)]
    [TestCase(Platform.MySQL, "u", null, "t", false)]
    public void ARebuiltTableIsMatchedByTheNameTheAuditGives(Platform platform, string audited, string schema, string table, bool expected) =>
        Assert.That(new TableTrigger("trigger", schema, table, "trg").IsOn(audited, platform), Is.EqualTo(expected));

    private static SqlScript Script(Platform platform, string text)
    {
        var script = new SqlScript { Name = "trigger.sql" };
        script.Batches.AddRange(platform == Platform.SqlServer ? text.Split("\nGO\n") : [text]);
        return script;
    }
}
