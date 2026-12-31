// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Delivery;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class NullKeyDeliveryTests : NullKeyDeliverySharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string SchemaOrDb => "public";
    protected override string PrimaryKey(string name) => $"nkd_{name}_pkey";
    protected override string Table(string name) => $"public.\"{Prefix}{name}\"";

    protected override string ComparedWithEquals(string script)
    {
        var edited = script.Edited("ARRAY[\"Source\".\"id\"] = ARRAY[\"Target\".\"id\"]", "\"Source\".\"id\" = \"Target\".\"id\"");
        return script.Contains("DELETE FROM") ? edited.Edited("ARRAY[\"DeleteSource\".\"id\"] = ARRAY[\"Target\".\"id\"]", "\"DeleteSource\".\"id\" = \"Target\".\"id\"") : edited;
    }

    protected override void LogWritesToTheRowWithoutAKey()
    {
        Exec($"CREATE TABLE {Table("log")} (w INT)");
        Exec("CREATE OR REPLACE FUNCTION public.nkd_written() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN IF COALESCE(NEW.id, OLD.id) IS NULL THEN INSERT INTO public.nkd_log VALUES (COALESCE(NEW.w, OLD.w)); END IF; RETURN NULL; END'");
        Exec($"CREATE TRIGGER nkd_writes AFTER INSERT OR UPDATE OR DELETE ON {Table("t")} FOR EACH ROW EXECUTE FUNCTION public.nkd_written()");
    }

    [OneTimeTearDown]
    public void DropTheTriggerFunction() => Exec("DROP FUNCTION IF EXISTS public.nkd_written() CASCADE");

    // A type each, as the column is declared, and a value as the file has it. PostgreSQL refused a comparison it cannot join by (#1111).
    [TestCase("int", "1")]
    [TestCase("varchar(10)", "\"a\"")]
    [TestCase("text", "\"a\"")]
    [TestCase("char(3)", "\"a\"")]
    [TestCase("\"char\"", "\"a\"")]
    [TestCase("numeric(10,2)", "1.0")]
    [TestCase("double precision", "1.5")]
    [TestCase("boolean", "true")]
    [TestCase("timestamptz", "\"2026-01-01\"")]
    [TestCase("interval", "\"1 day\"")]
    [TestCase("uuid", "\"00000000-0000-0000-0000-000000000001\"")]
    [TestCase("bytea", "\"YQ==\"")]
    [TestCase("int[]", "\"{1}\"")]
    [TestCase("bit(4)", "\"0001\"")]
    [TestCase("bit varying(4)", "\"001\"")]
    [TestCase("jsonb", "1")]
    [TestCase("inet", "\"10.0.0.1\"")]
    [TestCase("int4range", "\"[1,2)\"")]
    [TestCase("xid", "7")]
    [TestCase("nkd_mood", "\"happy\"")]
    [TestCase("nkd_whole", "1")]
    [TestCase("text COLLATE nkd_ci", "\"a\"")]
    public void AKeyOfEachType_IsMatchedWhereItIsNull(string type, string value)
    {
        Exec($"CREATE TABLE {Table("t")} (id {type}, w int)");
        var rows = $"[{{\"id\":{value},\"w\":1}},{{\"id\":null,\"w\":2}}]";
        Run(rows);
        var stored = Versions();

        Run(rows);
        Assert.That(Versions(), Is.EqualTo(stored), "no row is written when nothing differs");

        Run(rows.Edited("\"w\":2", "\"w\":3"));
        Assert.That(Scalar($"SELECT string_agg(w::text, ',' ORDER BY w) FROM {Table("t")}"), Is.EqualTo("1,3"));
    }

    // The check of the rows runs in a preview, and stands before the statement that turns the triggers off. xmin changes even when they are on again.
    [Test]
    public void APreview_TurnsNoTriggerOff_AndWritesNothing([Values] bool byScript, [Values("8", "9")] string x) => APreviewLeavesTheTableAlone(byScript, x, () =>
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = $"SELECT (SELECT string_agg(tgname || tgenabled::text || xmin::text, ',' ORDER BY tgname) FROM pg_trigger WHERE tgrelid = '{Table("t")}'::regclass) || '|' || " +
                          $"(SELECT string_agg(xmin::text || ctid::text, ',' ORDER BY ctid) FROM {Table("t")})";
        return cmd.ExecuteScalar()?.ToString();
    });

    // The preview said "Would DELIVER", and the deploy stopped at "column Source.id does not exist" or "operator does not exist".
    [Test]
    public void AMatchColumnOfATypeThatCannotBeOne_IsRefusedByName([Values("money", "json", "nkd_pt")] string type, [Values] bool whatIf)
    {
        WritePackage("");
        Exec($"CREATE TABLE {Table("t")} (id {type}, w int)");
        var table = $"{{ {Identity("t")}, \"Columns\": [ {{ \"Name\": \"id\", \"DataType\": \"{(type == "nkd_pt" ? "public.nkd_pt" : type)}\", \"Nullable\": true }}, {{ \"Name\": \"w\", \"DataType\": \"int\", \"Nullable\": true }} ]";
        WriteFile("Tables", "t.json", table + ", \"DataDelivery\": { \"ContentFile\": \"t.tabledata\", \"MergeType\": \"Insert/Update\", \"MatchColumns\": \"w,id\" } }");
        WriteFile("", "t.tabledata", "[{\"w\":1}]");

        var refused = Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true);

        Assert.That(refused.Log.Where(l => l != null), Has.Some.Contains($"its rows cannot be found by column 'id': a column of type {(type == "nkd_pt" ? "composite" : type)} cannot be a match column"), string.Join("\n", refused.Log));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.Zero);
    }

    // Every type on the list, as the server names it, and one that is not on it.
    [Test]
    public void EachTypeThatCannotBeAMatchColumn_IsKnownByItsServerName()
    {
        string[] refused = ["tsvector", "tsquery", "money", "json", "xml", "point", "polygon", "box", "circle", "line", "lseg", "path", "json[]", "box[]", "nkd_pt", "nkd_doc"];
        Exec($"CREATE TABLE {Table("t")} (ok int, ok_list money[], {string.Join(", ", refused.Select((t, i) => $"c{i} {t}"))})");
        using var cmd = Connection.CreateCommand();
        var types = MatchColumnTypes.OnServer(Platform, cmd, SchemaOrDb, $"{Prefix}t");

        Assert.Multiple(() =>
        {
            for (var i = 0; i < refused.Length; i++) Assert.That(MatchColumnTypes.Problem(Platform, [$"c{i}"], types), Is.Not.Null, refused[i]);
            Assert.That(MatchColumnTypes.Problem(Platform, ["ok", "ok_list"], types), Is.Null);
        });
    }

    // Inside an array a NULL one is empty too.
    [Test]
    public void AnEmptyArrayIsNotANullOne()
    {
        Exec($"CREATE TABLE {Table("t")} (id int[], w int)");

        Run("[{\"id\":\"{}\",\"w\":1},{\"id\":null,\"w\":2}]");
        Run("[{\"id\":\"{}\",\"w\":1},{\"id\":null,\"w\":3}]");

        Assert.That(Scalar($"SELECT string_agg(w::text, ',' ORDER BY w) FROM {Table("t")}"), Is.EqualTo("1,3"));
    }

    private object Versions() => Scalar($"SELECT string_agg(ctid || ' ' || xmin, ', ' ORDER BY w) FROM {Table("t")}");

    private void Run(string rows)
    {
        using var cmd = Connection.CreateCommand();
        Exec(MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, $"{Prefix}t", rows, "id", mergeUpdate: true, mergeDelete: true, disableTriggers: false, tokenizeScripts: false, mergeFilter: null,
            pgServerVersionNum: (int)Count("SELECT current_setting('server_version_num')::int / 10000")));
    }

    [OneTimeSetUp]
    public void CreateTheTypes()
    {
        Exec("CREATE TYPE public.nkd_mood AS ENUM ('sad', 'happy')");
        Exec("CREATE DOMAIN public.nkd_whole AS int");
        Exec("CREATE DOMAIN public.nkd_doc AS json");
        Exec("CREATE TYPE public.nkd_pt AS (x int, y int)");
        Exec("CREATE COLLATION public.nkd_ci (provider = icu, locale = 'und-u-ks-level2', deterministic = false)");
    }

    [OneTimeTearDown]
    public void DropTheTypes()
    {
        Exec("DROP TYPE IF EXISTS public.nkd_mood CASCADE");
        Exec("DROP DOMAIN IF EXISTS public.nkd_whole, public.nkd_doc CASCADE");
        Exec("DROP TYPE IF EXISTS public.nkd_pt CASCADE");
        Exec("DROP COLLATION IF EXISTS public.nkd_ci CASCADE");
    }
}
