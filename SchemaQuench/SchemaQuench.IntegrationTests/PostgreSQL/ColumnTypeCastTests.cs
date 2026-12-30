// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A column type change PostgreSQL has no automatic cast for. Where the explicit cast keeps every value or raises, the
/// deploy makes it with USING; where it can round, cut or merge a value without an error, the engine's refusal stands.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class ColumnTypeCastTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "ColumnTypeCast";

    private const string DropAll = "DROP SCHEMA IF EXISTS ctc CASCADE";

    [SetUp]
    public void CreateTypes() => Exec(DropAll + """
        ; CREATE SCHEMA ctc;
        CREATE TYPE ctc.mood AS ENUM ('ok', 'bad');
        CREATE DOMAIN ctc.d_positive AS integer CHECK (VALUE > 0);
        CREATE DOMAIN ctc.d_amount AS numeric(10,2);
        CREATE DOMAIN ctc.d_text AS text
        """);

    [TearDown]
    public void DropTypes() => Exec(DropAll);

    private void WriteTable(string type, string column = "", string columns = "", string table = "")
    {
        WritePackage("");
        WriteFile("Tables", "ctc.t.json", $$"""
            { "Schema": "ctc", "Name": "t"{{table}},
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "{{type}}", "Nullable": true{{column}} }{{columns}} ] }
            """);
    }

    private object LiveType(string column = "a") =>
        Scalar($"SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'ctc.t'::regclass AND attname = '{column}'");

    private object Value(int id = 1) => Scalar($"SELECT a::text FROM ctc.t WHERE id = {id}");

    private static string Lines(DeployResult result) => string.Join("\n", result.Log);

    [TestCase("text", "integer", " 42 ", "42")]
    [TestCase("varchar(10)", "bigint", "42", "42")]
    [TestCase("char(5)", "smallint", "42", "42")]
    [TestCase("text", "numeric", "1.2345678901234567890", "1.2345678901234567890")]
    [TestCase("text", "boolean", "yes", "true")]
    [TestCase("text", "uuid", "A0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11", "a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11")]
    [TestCase("text", "json", "{\"a\":1,\"a\":2}", "{\"a\":1,\"a\":2}")]
    [TestCase("text", "inet", "10.0.0.1/24", "10.0.0.1/24")]
    [TestCase("text", "macaddr", "08002b010203", "08:00:2b:01:02:03")]
    [TestCase("boolean", "integer", "true", "1")]
    [TestCase("text", "ctc.mood", "bad", "bad")]
    [TestCase("text", "ctc.d_positive", "7", "7")]
    [TestCase("ctc.d_text", "integer", "7", "7")]
    [TestCase("text[]", "integer[]", "{1,NULL,3}", "{1,NULL,3}")]
    [TestCase("text[]", "ctc.mood[]", "{ok,bad}", "{ok,bad}")]
    public void AnExactCast_ConvertsTheRows_AndARedeployChangesNothing(string from, string to, string value, string expected)
    {
        WriteTable(from);
        Deploy();
        Exec($"INSERT INTO ctc.t (id, a) VALUES (1, '{value}'), (2, NULL)");

        WriteTable(to);
        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(LiveType(), Is.EqualTo(to));
            Assert.That(Value(), Is.EqualTo(expected));
            Assert.That(Value(2), Is.EqualTo(DBNull.Value), "a null stays null");
        });
        Assert.That(Lines(Deploy()), Does.Not.Contain("Modified columns found"));
    }

    [TestCase("text", "integer", "1.5")]
    [TestCase("text", "integer", "")]
    [TestCase("text", "boolean", "2")]
    [TestCase("text", "ctc.mood", "OK")]
    [TestCase("text", "ctc.d_positive", "-1")]
    [TestCase("text[]", "integer[]", "{1,x}")]
    public void AValueTheNewTypeCannotHold_StopsTheDeploy_AndEveryRowIsAsItWas(string from, string to, string value)
    {
        WriteTable(from);
        Deploy();
        Exec($"INSERT INTO ctc.t (id, a) VALUES (1, '{value}')");
        WriteTable(to);
        var refused = Deploy(expectSuccess: false);
        Assert.Multiple(() =>
        {
            Assert.That(Lines(refused), Does.Contain("invalid input").Or.Contain("violates check constraint"), "the value is what is refused");
            Assert.That(LiveType(), Is.EqualTo(from));
            Assert.That(Value(), Is.EqualTo(value));
        });
    }

    // Each explicit cast here succeeds and changes the value it is given; the comment on the case says how.
    [TestCase("text", "numeric(10,2)", "1.239")] // rounds
    [TestCase("text", "ctc.d_amount", "1.239")] // rounds, by the domain's own modifier
    [TestCase("text[]", "numeric(10,2)[]", "{1.239}")] // rounds each element
    [TestCase("text", "double precision", "9007199254740993")] // becomes ...992
    [TestCase("text", "real", "0.123456789")] // drops digits
    [TestCase("text", "date", "2024-01-01 10:20")] // drops the time
    [TestCase("text", "timestamp without time zone", "2024-01-01 10:20+05")] // drops the zone
    [TestCase("text", "jsonb", "{\"a\":1,\"a\":2}")] // drops the first key
    [TestCase("text", "bit(2)", "1011")] // cuts
    [TestCase("integer", "boolean", "2")] // makes it true
    public void ACastThatCouldChangeAValue_IsNotMade(string from, string to, string value)
    {
        WriteTable(from);
        Deploy();
        Exec($"INSERT INTO ctc.t (id, a) VALUES (1, '{value}')");
        WriteTable(to);
        var refused = Deploy(expectSuccess: false);
        Assert.Multiple(() =>
        {
            Assert.That(Lines(refused), Does.Contain("cannot be cast automatically"));
            Assert.That(LiveType(), Is.EqualTo(from));
            Assert.That(Value(), Is.EqualTo(value));
        });
    }

    // With USING, varchar(3) would cut 'abcd' instead of refusing it: these must stay the engine's automatic cast.
    [TestCase("text", "character varying(3)")]
    [TestCase("text", "character(3)")]
    public void AnAutomaticCast_KeepsRefusingAValueThatDoesNotFit(string from, string to)
    {
        WriteTable(from);
        Deploy();
        Exec("INSERT INTO ctc.t (id, a) VALUES (1, 'abcd')");
        WriteTable(to);
        var refused = Deploy(expectSuccess: false);
        Assert.Multiple(() =>
        {
            Assert.That(Lines(refused), Does.Contain("value too long"));
            Assert.That(LiveType(), Is.EqualTo(from));
            Assert.That(Value(), Is.EqualTo("abcd"));
        });
    }

    [Test]
    public void AnAutomaticCast_IsWrittenWithoutUsing()
    {
        WriteTable("integer");
        Deploy();
        WriteTable("bigint");
        var log = Lines(Deploy(whatIf: true));
        Assert.That(log, Does.Contain("SET DATA TYPE INT8").And.Not.Contain("USING"));
    }

    // A cast a user created can do anything to a value, so the deploy does not reach for it.
    [Test]
    public void ACastTheUserCreated_IsNotMade()
    {
        Exec("CREATE FUNCTION ctc.mood_from(text) RETURNS ctc.mood LANGUAGE sql IMMUTABLE AS $$ SELECT 'bad'::ctc.mood $$; CREATE CAST (text AS ctc.mood) WITH FUNCTION ctc.mood_from(text)");
        WriteTable("text");
        Deploy();
        Exec("INSERT INTO ctc.t (id, a) VALUES (1, 'ok')");
        WriteTable("ctc.mood");
        var refused = Deploy(expectSuccess: false);
        Assert.Multiple(() =>
        {
            Assert.That(Lines(refused), Does.Contain("cannot be cast automatically"));
            Assert.That(Value(), Is.EqualTo("ok"));
        });
    }

    // The domain is not a type the loss classifier knows, but the cast the deploy makes keeps every value.
    [Test]
    public void AnExactCastFromADomain_IsNotReportedAsADestructiveChange()
    {
        WriteTable("ctc.d_text");
        Deploy();
        Exec("INSERT INTO ctc.t (id, a) VALUES (1, '42')");
        WriteTable("integer");
        var changed = Deploy(settings: new Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = "fail" });
        Assert.Multiple(() =>
        {
            Assert.That(Value(), Is.EqualTo("42"));
            Assert.That(Lines(changed), Does.Not.Contain("Destructive change"));
        });
    }

    [TestCase("'5'", "7", "7")]
    [TestCase("'5'", "'5'", "5")]
    [TestCase("'5'", null, null)]
    [TestCase(null, "7", "7")]
    public void ADefault_IsTheDeclaredOneAfterwards(string from, string to, string expected)
    {
        static string Default(string value) => value == null ? "" : $", \"Default\": \"{value}\"";
        WriteTable("text", Default(from));
        Deploy();
        Exec("INSERT INTO ctc.t (id, a) VALUES (1, '42')");
        WriteTable("integer", Default(to));
        Deploy();
        Exec("INSERT INTO ctc.t (id) VALUES (2)");
        Assert.Multiple(() =>
        {
            Assert.That(Value(), Is.EqualTo("42"));
            Assert.That(Value(2), Is.EqualTo((object)expected ?? DBNull.Value));
        });
    }

    [Test]
    public void AnIndexAndAGeneratedColumnOverTheColumn_AreBack()
    {
        const string generated = """, { "Name": "g", "DataType": "text", "Nullable": true, "Generated": "ALWAYS", "GenerationExpression": "COALESCE(a, a)", "Virtual": false }""";
        const string index = """, "Indexes": [ { "Name": "ix_ctc_a", "IndexColumns": "a" } ]""";
        WriteTable("text", columns: generated, table: index);
        Deploy();
        Exec("INSERT INTO ctc.t (id, a) VALUES (1, '42')");
        WriteTable("integer", columns: generated.Replace("\"text\"", "\"integer\""), table: index);
        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(LiveType(), Is.EqualTo("integer"));
            Assert.That(Scalar("SELECT g FROM ctc.t"), Is.EqualTo(42));
            Assert.That(Count("SELECT count(*) FROM pg_indexes WHERE schemaname = 'ctc' AND indexname = 'ix_ctc_a'"), Is.EqualTo(1));
        });
    }

    [Test]
    public void AColumnOfAnotherType_BecomesAnIdentity([Values("text", "numeric")] string from)
    {
        Exec($"CREATE TABLE ctc.t (id integer NOT NULL, a {from} NOT NULL)");
        Exec("INSERT INTO ctc.t VALUES (1, '42')");
        WritePackage("");
        WriteFile("Tables", "ctc.t.json", """
            { "Schema": "ctc", "Name": "t",
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "integer", "Nullable": false, "Generated": "GENERATED BY DEFAULT AS IDENTITY (START WITH 100)" } ] }
            """);
        Deploy();
        Exec("INSERT INTO ctc.t (id) VALUES (2)");
        Assert.Multiple(() =>
        {
            Assert.That(Value(), Is.EqualTo("42"));
            Assert.That(Value(2), Is.EqualTo("100"));
        });
    }

    [Test]
    public void APartitionedTable_ConvertsEveryPartition()
    {
        // The second partition holds its columns in another order, and the cast names the column.
        Exec("""
            CREATE TABLE ctc.t (id integer NOT NULL, a text DEFAULT '5') PARTITION BY RANGE (id);
            CREATE TABLE ctc.t1 PARTITION OF ctc.t FOR VALUES FROM (0) TO (10);
            CREATE TABLE ctc.t2 (a text DEFAULT '6', id integer NOT NULL);
            ALTER TABLE ctc.t ATTACH PARTITION ctc.t2 FOR VALUES FROM (10) TO (20);
            INSERT INTO ctc.t (id, a) VALUES (1, '42'), (11, '43')
            """);
        WriteTable("integer", ", \"Default\": \"5\"");
        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(Value(), Is.EqualTo("42"));
            Assert.That(Value(11), Is.EqualTo("43"));
            Assert.That(Scalar("SELECT string_agg(format_type(atttypid, atttypmod), ',') FROM pg_attribute WHERE attrelid IN ('ctc.t1'::regclass, 'ctc.t2'::regclass) AND attname = 'a'"), Is.EqualTo("integer,integer"));
        });
    }

    // A rebuild copies the rows with INSERT ... SELECT, which has the same automatic casts and no others.
    [TestCase("integer", " 42 ", "42")]
    [TestCase("numeric(10,2)", "1.239", null)]
    public void ARebuiltTable_CopiesThroughTheSameCast(string to, string value, string expected)
    {
        const string rebuild = """, "RebuildPolicy": { "Mode": "ALWAYS" }""";
        WriteTable("text", table: rebuild);
        Deploy();
        Exec($"INSERT INTO ctc.t (id, a) VALUES (1, '{value}')");
        var before = Scalar("SELECT 'ctc.t'::regclass::oid::bigint");
        WriteTable(to, table: rebuild);
        var result = Deploy(expectSuccess: expected != null);
        Assert.Multiple(() =>
        {
            Assert.That(Value(), Is.EqualTo(expected ?? value));
            Assert.That(LiveType(), Is.EqualTo(expected == null ? "text" : to));
            if (expected == null) Assert.That(Lines(result), Does.Contain("is of type numeric but expression is of type text"));
            else Assert.That(Scalar("SELECT 'ctc.t'::regclass::oid::bigint"), Is.Not.EqualTo(before), "setup: the table was rebuilt");
        });
    }

    [Test]
    public void APreview_ShowsTheCast_AndOnlineApplyRunsItAsWritten()
    {
        WriteTable("text");
        Deploy();
        Exec("INSERT INTO ctc.t (id, a) VALUES (1, '42')");
        WriteTable("integer");
        var preview = Deploy(whatIf: true);
        Assert.Multiple(() =>
        {
            Assert.That(Lines(preview), Does.Match("SET DATA TYPE (INT4) USING a::\\1"));
            Assert.That(LiveType(), Is.EqualTo("text"));
        });
        var applied = Deploy(settings: new Dictionary<string, string> { ["OnlineApply"] = "Prefer" });
        Assert.Multiple(() =>
        {
            Assert.That(applied.Log, Has.Some.Contains("not covered by OnlineApply"));
            Assert.That(Value(), Is.EqualTo("42"));
        });
    }

    [Test]
    public void AColumnNameThatNeedsQuotes_IsQuotedInTheCast()
    {
        void Write(string type)
        {
            WritePackage("");
            WriteFile("Tables", "ctc.t.json", $$"""{ "Schema": "ctc", "Name": "t", "Columns": [ { "Name": "Order No", "DataType": "{{type}}", "Nullable": true } ] }""");
        }
        Write("text");
        Deploy();
        Exec("INSERT INTO ctc.t VALUES ('42')");
        Write("integer");
        Deploy();
        Assert.That(Scalar("SELECT \"Order No\" FROM ctc.t"), Is.EqualTo(42));
    }
}
