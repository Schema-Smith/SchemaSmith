// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class RebuildTriggerTests : RebuildTriggerSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "RebuildTriggerProduct";
    protected override string SchemaJson => "\"Schema\": \"public\", ";
    protected override string DropTable => $"DROP TABLE IF EXISTS public.{Table}; DROP FUNCTION IF EXISTS public.{Trigger}_fn(); DROP TABLE IF EXISTS public.{Table}_other";
    protected override string TriggerScript => $"""
        CREATE OR REPLACE FUNCTION public.{Trigger}_fn() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.amount < 0 THEN NEW.amount := 0; END IF; RETURN NEW; END $$;
        DROP TRIGGER IF EXISTS {Trigger} ON public.{Table};
        CREATE TRIGGER {Trigger} BEFORE INSERT ON public.{Table} FOR EACH ROW EXECUTE FUNCTION public.{Trigger}_fn();
        """;
    protected override string CountTriggers => $"SELECT COUNT(*) FROM pg_trigger WHERE tgname = '{Trigger}' AND tgrelid = 'public.{Table}'::regclass";
    protected override void ForgetTheRunOnceScripts() => Exec($"DELETE FROM \"SchemaSmith\".\"CompletedMigrationScripts\" WHERE \"ProductName\" = '{ProductName}'");

    // A rule goes with the old table as a trigger does.
    [Test]
    public void ARuleNoScriptCreates_RefusesTheRebuild_AndStays([Values] bool whatIf)
    {
        FirstDeploy();
        Exec(CreateByHand);
        WriteFile("Triggers", "trigger.sql", TriggerScript);
        Exec($"CREATE RULE keep_rows AS ON DELETE TO public.{Table} DO INSTEAD NOTHING");
        Declare("bigint");

        AssertRefused(Deploy(whatIf: whatIf, expectSuccess: false), "rule keep_rows");
        Assert.That(Count("SELECT COUNT(*) FROM pg_rules WHERE rulename = 'keep_rows'"), Is.EqualTo(1));
    }

    [Test]
    public void ARuleOfTheTriggersFolder_IsThereAfterTheRebuild()
    {
        FirstDeploy();
        WriteFile("Triggers", "rule.sql", $"CREATE OR REPLACE RULE keep_rows AS ON DELETE TO public.{Table} DO INSTEAD NOTHING;");
        Deploy();
        Declare("bigint");

        Deploy();

        Assert.That(Count("SELECT COUNT(*) FROM pg_rules WHERE rulename = 'keep_rows'"), Is.EqualTo(1));
    }
}
