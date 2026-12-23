// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class RefusedDeliveryTests : RefusedDeliverySharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "RefusedDeliveryProduct";

    protected override string PrimaryKey(string name) => $"rfd_{name}_pkey";
    protected override string DateTimeType => "TIMESTAMP(0)";
    protected override string BinaryType => "BYTEA";
    protected override string Table(string name) => $"public.rfd_{name}";

    protected override void AssertRedeliveryTouchesNothing(Action redeliver, string table, int id)
    {
        var version = Scalar($"SELECT xmin::text FROM {table} WHERE id = {id}");
        redeliver();
        Assert.That(Scalar($"SELECT xmin::text FROM {table} WHERE id = {id}"), Is.EqualTo(version), "the row was updated");
    }

    protected override void CreateTrigger(string name)
    {
        Exec("CREATE OR REPLACE FUNCTION public.rfd_nothing() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END'");
        Exec($"CREATE TRIGGER {name} AFTER INSERT ON {Table("row")} FOR EACH ROW EXECUTE FUNCTION public.rfd_nothing()");
        if (name == "rfd_on") Exec($"ALTER TABLE {Table("row")} ENABLE ALWAYS TRIGGER {name}");
    }

    [TearDown]
    public void DropFunction() => Exec("DROP FUNCTION IF EXISTS public.rfd_nothing() CASCADE");

    protected override void DisableTrigger(string name) => Exec($"ALTER TABLE {Table("row")} DISABLE TRIGGER {name}");
    protected override string TriggerStates() =>
        $"{Scalar("SELECT string_agg(tgname || '=' || tgenabled::text, ', ' ORDER BY tgname) FROM pg_trigger WHERE tgrelid = 'public.rfd_row'::regclass")}";
}
