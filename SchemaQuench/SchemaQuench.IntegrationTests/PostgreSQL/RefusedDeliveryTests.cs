// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data.Common;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;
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
    protected override string Table(string name) => $"public.\"rfd_{name}\"";

    [TestCase("[null]")]
    [TestCase("{\"id\":1,\"u\":5,\"n\":9}")]
    [TestCase("null")]
    [TestCase("{\"rows\":[{\"id\":1,\"u\":5,\"n\":9}]}")]
    public void AScriptWhoseSecondCopyIsNotAListOfRows_IsRefused(string second) =>
        AScriptOfAnEarlierReleaseWhoseSecondCopyIsNotAListOfRows_IsRefused_AndTheTableKeepsItsRow(second);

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
    protected override string SinglePrecisionType => "REAL";
    protected override string DoublePrecisionType => "DOUBLE PRECISION";
    // Deferrable unique and exclusion constraints are enforced by triggers too.
    [TestCase("UNIQUE (t) DEFERRABLE")]
    [TestCase("EXCLUDE USING btree (t WITH =) DEFERRABLE")]
    public void MergeDisableTriggers_LeavesDeferrableConstraintsEnforced(string constraint)
    {
        DeployWithOneRow();
        Exec($"UPDATE {Table("row")} SET t = 5");
        Exec($"ALTER TABLE {Table("row")} ADD CONSTRAINT rfd_deferrable {constraint}");

        Assert.Catch<DbException>(() => Exec(MergeWithTriggersOff("rfd_row", "[{\"id\":2,\"n\":2,\"t\":5}]")));

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE t = 5"), Is.EqualTo(1), "the second row with the value is refused");
    }

    protected override void CreateTriggerThatRefusesDeletes(string table) => Exec($"""
        CREATE OR REPLACE FUNCTION public.rfd_nothing() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RAISE EXCEPTION ''kept''; END';
        CREATE TRIGGER rfd_kept AFTER DELETE ON {Table(table)} FOR EACH ROW EXECUTE FUNCTION public.rfd_nothing();
        """);

    // Before 17 the delete is a statement of its own.
    [Test]
    public void MergeDisableTriggers_CoversTheRowsTheDeliveryDeletes()
    {
        DeployWithOneRow();
        CreateTriggerThatRefusesDeletes("row");
        WriteTables("Insert/Update/Delete", "[ { \"id\": 2, \"n\": 2 } ]", ", \"MergeDisableTriggers\": true");

        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 1"), Is.Zero);
        Assert.Catch<DbException>(() => Exec($"DELETE FROM {Table("row")}"), "the trigger is back on");
    }

    // 15 and 16 refuse MERGE on a table that has a rule, also when the rule is off.
    [TestCase("Insert/Update/Delete", 1)]
    [TestCase("Insert/Update", 2)]
    public void MergeDisableRules_CoversEveryRowOfTheDelivery_AndPutsEachRuleBackAsItWas(string mergeType, int rows)
    {
        DeployWithOneRow();
        Exec($"""
            CREATE RULE rfd_no_delete AS ON DELETE TO {Table("row")} DO INSTEAD NOTHING;
            CREATE RULE rfd_no_insert AS ON INSERT TO {Table("row")} DO INSTEAD NOTHING;
            CREATE RULE rfd_off AS ON UPDATE TO {Table("row")} DO INSTEAD NOTHING;
            ALTER TABLE {Table("row")} ENABLE ALWAYS RULE rfd_no_insert;
            ALTER TABLE {Table("row")} DISABLE RULE rfd_off;
            """);
        WriteTables(mergeType, "[ { \"id\": 2, \"n\": 2 } ]", ", \"MergeDisableRules\": true");

        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 2"), Is.EqualTo(1));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.EqualTo(rows));
        Assert.That(Count($"SELECT COUNT(*) FROM pg_rewrite WHERE ev_class = '{Table("row")}'::regclass AND (rulename, ev_enabled) IN (('rfd_no_delete', 'O'), ('rfd_no_insert', 'A'), ('rfd_off', 'D'))"), Is.EqualTo(3));
    }

    // PostgreSQL lets nobody alter a table while a deferred check of its rows waits.
    [TestCase("MergeDisableTriggers", "row")]
    [TestCase("MergeDisableTriggers", "parent")]
    [TestCase("MergeDisableRules", "row")]
    [TestCase("MergeDisableRules", "parent")]
    public void ADeliveryWithTriggersOrRulesOff_IsStored_WhereItsForeignKeyIsDeferred(string setting, string delivered)
    {
        DeployWithOneRow();
        Exec($"INSERT INTO {Table("parent")} (id) VALUES (1), (9)");
        var key = Convert.ToString(Scalar($"SELECT conname FROM pg_constraint WHERE conrelid = '{Table("row")}'::regclass AND contype = 'f'"));
        Exec($"ALTER TABLE {Table("row")} ALTER CONSTRAINT {key} DEFERRABLE INITIALLY DEFERRED");
        CreateTrigger("rfd_on");
        Exec($"""
            CREATE TRIGGER rfd_p AFTER DELETE ON {Table("parent")} FOR EACH ROW EXECUTE FUNCTION public.rfd_nothing();
            CREATE RULE rfd_r AS ON DELETE TO {Table("row")} DO INSTEAD NOTHING;
            CREATE RULE rfd_r AS ON DELETE TO {Table("parent")} DO INSTEAD NOTHING;
            """);
        using var cmd = Connection.CreateCommand();
        var script = MergeScriptHelper.BuildMergeScript(Platform.PostgreSQL, cmd, "public", $"rfd_{delivered}", delivered == "row" ? "[{\"id\":2,\"n\":2,\"pid\":1}]" : "[{\"id\":1}]", "id",
            mergeUpdate: true, mergeDelete: true, disableTriggers: setting == "MergeDisableTriggers", tokenizeScripts: false, mergeFilter: null, disableRules: setting == "MergeDisableRules",
            pgServerVersionNum: (int)Count("SELECT current_setting('server_version_num')::int / 10000"));

        // The rows that are in the way of the other setting's half.
        if (setting == "MergeDisableTriggers") Exec($"DROP RULE rfd_r ON {Table("row")}; DROP RULE rfd_r ON {Table("parent")}");
        Exec(script);

        Assert.That(Count(delivered == "row" ? $"SELECT COUNT(*) FROM {Table("row")} WHERE pid = 1" : $"SELECT COUNT(*) FROM {Table("parent")}"), Is.EqualTo(1));
        Exec("BEGIN");
        try
        {
            Exec($"INSERT INTO {Table("row")} (id, n, pid) VALUES (7, 7, 77)");
            Assert.That(Assert.Catch<DbException>(() => Exec("COMMIT")).Message, Does.Contain("foreign key"), "the key is deferred as before");
        }
        finally { Exec("ROLLBACK"); }
    }

    // Before PostgreSQL 13 a partition's copy of its table's trigger is marked internal, like the ones that enforce keys.
    [Test]
    public void MergeDisableTriggers_TurnsOffAPartitionsCopyOfATrigger()
    {
        Exec("""
            DROP TABLE IF EXISTS public.rfd_part, public.rfd_fired;
            DROP ROLE IF EXISTS rfd_owner;
            CREATE ROLE rfd_owner NOSUPERUSER;
            GRANT USAGE ON SCHEMA public TO rfd_owner;
            CREATE TABLE public.rfd_fired (id INT);
            CREATE TABLE public.rfd_part (id INT PRIMARY KEY, n INT) PARTITION BY RANGE (id);
            CREATE TABLE public.rfd_part_1 PARTITION OF public.rfd_part FOR VALUES FROM (0) TO (100);
            CREATE OR REPLACE FUNCTION public.rfd_nothing() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN INSERT INTO public.rfd_fired VALUES (NEW.id); RETURN NEW; END';
            CREATE TRIGGER rfd_t AFTER INSERT ON public.rfd_part FOR EACH ROW EXECUTE FUNCTION public.rfd_nothing();
            """);
        try
        {
            Exec(MergeWithTriggersOff("rfd_part", "[{\"id\":1,\"n\":1}]", withDescendants: true));
            Assert.That(Count("SELECT COUNT(*) FROM public.rfd_fired"), Is.Zero, "the trigger is off for the delivery");
            Exec("INSERT INTO public.rfd_part VALUES (2, 2)");
            Assert.That(Count("SELECT COUNT(*) FROM public.rfd_fired"), Is.EqualTo(1), "and back on after it");

            Exec("ALTER TABLE public.rfd_part OWNER TO rfd_owner; ALTER TABLE public.rfd_part_1 OWNER TO rfd_owner");
            var script = MergeWithTriggersOff("rfd_part", "[{\"id\":3,\"n\":3}]", withDescendants: true);
            Exec("SET ROLE rfd_owner");
            if (Count("SELECT current_setting('server_version_num')::int") >= 130000) Assert.DoesNotThrow(() => Exec(script), "the owner may turn it off");
            else Assert.That(Assert.Catch<DbException>(() => Exec(script)).Message, Does.Contain("is a system trigger"), "only a superuser may");
        }
        finally
        {
            Exec("RESET ROLE; DROP TABLE IF EXISTS public.rfd_part, public.rfd_fired; REVOKE USAGE ON SCHEMA public FROM rfd_owner; DROP ROLE rfd_owner");
        }
    }

    private string MergeWithTriggersOff(string table, string rows, bool withDescendants = false)
    {
        var major = (int)Count("SELECT current_setting('server_version_num')::int / 10000");
        using var cmd = Connection.CreateCommand();
        return MergeScriptHelper.BuildMergeScript(Platform.PostgreSQL, cmd, "public", table, rows, "id",
            mergeUpdate: true, mergeDelete: false, disableTriggers: true, tokenizeScripts: false, mergeFilter: null, updateDescendents: withDescendants, pgServerVersionNum: major);
    }

    // The table has a foreign key, whose triggers only a superuser may turn off.
    [TestCase("rfd_row", "[{\"id\":2,\"n\":2}]")]
    [TestCase("rfd_parent", "[{\"id\":2}]")]
    public void MergeDisableTriggers_IsOpenToTheTablesOwner(string table, string rows)
    {
        DeployWithOneRow();
        CreateTrigger("rfd_on");
        var before = TriggerStates();
        const string role = "rfd_owner";
        Exec($"DROP ROLE IF EXISTS {role}; CREATE ROLE {role} NOSUPERUSER; GRANT USAGE ON SCHEMA public TO {role}; GRANT SELECT ON {Table("parent")} TO {role}; ALTER TABLE public.{table} OWNER TO {role}");
        try
        {
            var script = MergeWithTriggersOff(table, rows);
            Exec($"SET ROLE {role}");
            Exec(script);
        }
        finally
        {
            Exec("RESET ROLE");
            Exec($"REASSIGN OWNED BY {role} TO CURRENT_USER; DROP OWNED BY {role}; DROP ROLE {role}");
        }
        Assert.That(Count($"SELECT COUNT(*) FROM public.{table} WHERE id = 2"), Is.EqualTo(1));
        Assert.That(TriggerStates(), Is.EqualTo(before));
    }

    // Its lock on the table is the one that disabling a trigger takes; the change itself is not visible from here.
    protected override string WaitingSessionSql() => $"""
        SELECT l.pid FROM pg_locks l
         WHERE l.relation = '{Table("row")}'::regclass AND l.mode = 'ShareRowExclusiveLock' AND l.granted AND pg_backend_pid() = ANY(pg_blocking_pids(l.pid))
        """;
    protected override string TriggerStates() =>
        $"{Scalar("SELECT string_agg(tgname || '=' || tgenabled::text, ', ' ORDER BY tgname) FROM pg_trigger WHERE tgrelid = 'public.rfd_row'::regclass")}";

    // The column owns the old sequence beside the identity's own. Two tables that reference each other are filled in two passes.
    [Test]
    public void ASerialColumnThatBecameAnIdentity_NumbersNewRowsAfterTheDeliveredOnes([Values] bool inTwoPasses)
    {
        WritePackage("");
        void Write(string type, bool delivered)
        {
            foreach (var (name, other) in new[] { ("row", "parent"), ("parent", "row") })
                WriteFile("Tables", $"{name}.json", $$"""
                    { {{Identity(name)}}, "Columns": [ { "Name": "id", {{type}}, "Nullable": false }, { "Name": "ref", "DataType": "INT", "Nullable": true } ],
                      "Indexes": [ { "Name": "{{PrimaryKey(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ]
                      {{(inTwoPasses ? $", \"ForeignKeys\": [ {{ \"Name\": \"fk_rfd_{name}_ref\", \"Columns\": \"ref\", {Related(other)}, \"RelatedColumns\": \"id\" }} ]" : "")}}{{(delivered ? $", \"DataDelivery\": {{ \"ContentFile\": \"{name}.tabledata\", \"MergeType\": \"Insert/Update\" }}" : "")}} }
                    """);
        }
        Write("\"DataType\": \"serial\"", delivered: false);
        Deploy();
        Write("\"DataType\": \"integer\", \"Generated\": \"GENERATED BY DEFAULT AS IDENTITY\"", delivered: true);
        foreach (var name in new[] { "row", "parent" }) WriteFile("", $"{name}.tabledata", """[ { "id": 1, "ref": 2 }, { "id": 2, "ref": 1 } ]""");

        Deploy(deliverData: true);

        foreach (var name in new[] { "row", "parent" })
            Assert.That(Count($"INSERT INTO {Table(name)} (ref) VALUES (NULL) RETURNING id"), Is.EqualTo(3), name);
    }

    // The table's own row type stands for a composite type, which only the server knows for one.
    [TestCase("money")]
    [TestCase("tsvector")]
    [TestCase("rfd_parent")]
    public void AValueOfATypeThatIsLeftOut_IsRefused(string type) =>
        AValueForAColumnADeliveryCannotWrite_IsRefused(type, "tsvector GENERATED ALWAYS AS (to_tsvector('english', 'a')) STORED", "\"5\"");
}
