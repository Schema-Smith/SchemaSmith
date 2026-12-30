// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.Delivery;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Delivery;

/// <summary>What SchemaQuench and an in-process caller do to a script around sending its batches.</summary>
[TestFixture]
public class DataScriptTests
{
    private const string JsonTable = "INSERT INTO t SELECT * FROM JSON_TABLE(@j, '$[*]' COLUMNS (b BIGINT PATH '$.b')) jt;";

    private static IDbCommand On(string serverVersion, ConnectionState state = ConnectionState.Open, int postgreSql = 0)
    {
        var command = Substitute.For<IDbCommand>();
        command.Parameters.Returns(Substitute.For<IDataParameterCollection>());
        command.Connection!.State.Returns(state);
        command.ExecuteScalar().Returns(_ => command.CommandText switch { "SELECT VERSION()" => serverVersion, "SELECT DATABASE()" => "current", "SHOW server_version_num" => $"{postgreSql}", _ => null });
        return command;
    }

    private static string Misspelled(string file = null) =>
        $"SET @j = {GeneratedScriptContent.MarkFor(file ?? "t.tabledata", file != null, ["Id"], [])}'[{{\"id\":1}}]';";

    [TestCase(@"C:\Package\Table Data\Populate t.sql", "Populate t.sql calls JSON_TABLE")]
    [TestCase("", "The script calls JSON_TABLE")]
    [TestCase(null, "The script calls JSON_TABLE")]
    public void Check_RefusesAnUnmarkedJsonTable_WhereItStoresLargeIntegersWrongly(string path, string starts)
    {
        var refusal = Assert.Throws<InvalidOperationException>(() => DataScript.Check(On("8.0.12"), Platform.MySQL, path, ["SELECT 1", JsonTable]));

        Assert.That(refusal!.Message, Does.StartWith(starts));
    }

    [TestCase(Platform.MySQL, "8.0.13")]
    [TestCase(Platform.MariaDb, "10.6.20-MariaDB")]
    public void Check_LetsJsonTableRun_WhereItIsRight(Platform platform, string version) =>
        Assert.DoesNotThrow(() => DataScript.Check(On(version), platform, "t.sql", [JsonTable]));

    [Test]
    public void Check_JudgesWhatRuns_NotTheTextOfAModule()
    {
        const string view = "CREATE VIEW v AS SELECT * FROM JSON_TABLE('[]', '$[*]' COLUMNS (b BIGINT PATH '$.b')) jt;";

        Assert.DoesNotThrow(() => DataScript.Check(On("8.0.12"), Platform.MySQL, "v.sql", [view]));
        Assert.Throws<InvalidOperationException>(() => DataScript.Check(On("8.0.12"), Platform.MySQL, "v.sql", [view + JsonTable]));
    }

    [Test]
    public void Check_AsksTheServerNothing_ForAScriptThatNeedsNoAnswer()
    {
        var command = On("8.0.12");

        DataScript.Check(command, Platform.MySQL, "t.sql", ["SELECT 1"]);
        DataScript.Check(command, Platform.SqlServer, "t.sql", [JsonTable]);

        command.DidNotReceive().ExecuteScalar();
    }

    [TestCase("Populate t.sql", "Populate t.sql has the key 'id'")]
    [TestCase("", "The script has the key 'id'")]
    [TestCase(null, "The script has the key 'id'")]
    public void Check_RefusesAKeyInAnotherCase_OnEveryEngine(string path, string starts)
    {
        foreach (var platform in new[] { Platform.SqlServer, Platform.PostgreSQL, Platform.MySQL, Platform.MariaDb })
            Assert.That(() => DataScript.Check(On("8.4.0"), platform, path, [Misspelled()]), Throws.TypeOf<DataException>().With.Message.StartsWith(starts), $"{platform}");
    }

    // Releases before 2026.12.0 wrote no mark that lets a deploy rewrite the clause for these patches.
    private static string Older(string data, string paths = "`t` LONGTEXT PATH '$.t'") =>
        $"SET @json_data = '{data}';\nINSERT INTO x SELECT * FROM JSON_TABLE(\n  @json_data,\n  '$[*]' COLUMNS (`id` INT PATH '$.id', {paths})) AS jt;";

    [TestCase("8.0.13")]
    [TestCase("8.0.20-log")]
    public void Check_RefusesANullInAnOlderScript_WhereJsonTableMisreadsIt(string version)
    {
        foreach (var preview in new[] { false, true })
            Assert.That(() => DataScript.Check(On(version), Platform.MySQL, "Populate t.sql", [Older("""[{"id":1,"t":"a"},{"id":2,"t":null}]""")], preview),
                Throws.TypeOf<DataException>().With.Message.EqualTo("The data in Populate t.sql has a null for column 't', in row 2, and the script reads it with JSON_TABLE, which on MySQL " +
                    $"{version} does not read a Json null as NULL: a text column would get the text 'null' (MySQL fixed it in 8.0.21). No row was changed. " +
                    "Generate the script again with this release's DataTongs."));
        Assert.That(() => DataScript.Check(On(version), Platform.MySQL, null, [Older("""[{"t":null}]""")]), Throws.TypeOf<DataException>().With.Message.StartsWith("The data in the script has a null"));
    }

    [TestCase("`a b` LONGTEXT PATH '$.\"a b\"'", "a b")]
    [TestCase("`it's` LONGTEXT PATH '$.\"it''s\"'", "it's")]
    [TestCase("`q` LONGTEXT PATH '$.\"a\\\\\"b\"'", "a\"b")]
    public void Check_KnowsAColumn_HoweverItsPathIsWritten(string path, string column)
    {
        var data = Newtonsoft.Json.JsonConvert.SerializeObject(new[] { new System.Collections.Generic.Dictionary<string, object> { [column] = null } });

        Assert.That(() => DataScript.Check(On("8.0.15"), Platform.MySQL, "t.sql", [Older(data.Replace("\\", @"\\").Replace("'", "''"), path)]),
            Throws.TypeOf<DataException>().With.Message.Contains($"null for column '{column}'"));
    }

    [TestCase("8.0.21", """[{"id":1,"t":null}]""", TestName = "AServerThatReadsANullRightly")]
    [TestCase("8.0.15", """[{"id":1,"t":"null"},{"id":2}]""", TestName = "NoNull")]
    [TestCase("8.0.15", """[{"id":1,"t":"a","note":null}]""", TestName = "ANullTheScriptDoesNotRead")]
    [TestCase("8.0.15", """[{"id":1,"t":"PATH ''$.note''","note":null}]""", TestName = "APathInTheData")]
    public void Check_LetsAnOlderScriptRun(string version, string data) =>
        Assert.DoesNotThrow(() => DataScript.Check(On(version), Platform.MySQL, "t.sql", [Older(data)]));

    [Test]
    public void Check_LetsAMarkedScriptRun_WithANull() =>
        Assert.DoesNotThrow(() => DataScript.Check(On("8.0.15"), Platform.MySQL, "t.sql",
            ["SET @json_data = '[{\"b\":null}]';", Marked.Replace("@j,", "@json_data,")]));

    // Up to 2026.12.0 a script for PostgreSQL before 17 deleted in a statement of its own, after the block that switches back on.
    private static string DeletesLast(bool triggers, bool rules, bool deletes = true, string tag = "$SchemaSmithData$") =>
        (rules ? "ALTER TABLE ONLY \"public\".\"t\" DISABLE RULE \"r\";\n" : "") + $"\nDO {tag}\nDECLARE\n  v_json JSON = '[]';\nBEGIN\n"
        + (triggers ? "ALTER TABLE ONLY \"public\".\"t\" DISABLE TRIGGER ALL;" : "") + "\nMERGE INTO ONLY \"public\".\"t\" AS \"Target\" USING s ON true;\n"
        + (triggers ? "ALTER TABLE ONLY \"public\".\"t\" ENABLE TRIGGER ALL;" : "") + $"\n\nEND {tag} LANGUAGE plpgsql;\n"
        + (rules ? "\nALTER TABLE ONLY \"public\".\"t\" ENABLE RULE \"r\";\nALTER TABLE ONLY \"public\".\"t\" ENABLE RULE \"q\";" : "")
        + (deletes ? "\nDELETE FROM ONLY \"public\".\"t\" AS \"Target\"\n WHERE NOT EXISTS (SELECT 1);" : "");

    private static IReadOnlyList<string> CheckOnPostgreSql(int version, string script, bool preview = false) =>
        DataScript.Check(On("", postgreSql: version), Platform.PostgreSQL, @"C:\Package\Populate t.sql", [script], preview);

    [TestCase(120022, true, "deletes rows after it turns the table's rules back on")]
    [TestCase(140025, true, "deletes rows after it turns the table's rules back on")]
    [TestCase(150020, true, "PostgreSQL 15 and 16 refuse")]
    [TestCase(160016, false, "PostgreSQL 15 and 16 refuse")]
    [TestCase(170012, true, "deletes rows after it turns the table's rules back on")]
    public void Check_RefusesAnOlderScriptThatTurnsRulesOff_WhereItCannotDeliver(int version, bool deletes, string why)
    {
        foreach (var preview in new[] { false, true })
            foreach (var script in new[] { DeletesLast(false, true, deletes), DeletesLast(true, true, deletes, tag: "$$").Replace("\n", "\r\n") })
                Assert.That(() => CheckOnPostgreSql(version, script, preview), Throws.InvalidOperationException.With.Message.StartsWith("Populate t.sql ")
                    .And.Message.Contains(why).And.Message.EndsWith("Generate the script again with this release's DataTongs."));
    }

    [TestCase(120022)]
    [TestCase(140025)]
    [TestCase(170012)]
    public void Check_LetsAnOlderScriptThatTurnsRulesOffRun_WhereItDeliversRight(int version) =>
        Assert.That(CheckOnPostgreSql(version, DeletesLast(false, true, deletes: false)), Is.Empty);

    [Test]
    public void Check_WarnsOfAnOlderScript_ThatDeletesWithTheTriggersOn()
    {
        foreach (var preview in new[] { false, true })
            Assert.That(CheckOnPostgreSql(160016, DeletesLast(true, false), preview), Has.Count.EqualTo(1).And.One.StartsWith("Populate t.sql deletes rows after it turns the table's triggers back on"));
    }

    [Test]
    public void Check_SaysNothingOfAScript_WithNothingTurnedOff_OrNoDelete()
    {
        Assert.Multiple(() =>
        {
            foreach (var version in new[] { 120022, 150020, 160016, 170012 })
            {
                Assert.That(CheckOnPostgreSql(version, DeletesLast(false, false)), Is.Empty);
                Assert.That(CheckOnPostgreSql(version, DeletesLast(true, false, deletes: false)), Is.Empty);
            }
            Assert.That(DataScript.Check(On("8.4.0"), Platform.MySQL, "t.sql", ["SELECT 1"]), Is.Empty);
        });
    }

    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void BatchFor_CorrectsTheRowSourceOfAnEarlierRelease(Platform platform)
    {
        var batch = DataScript.BatchFor(On("8.4.0"), platform, $"INSERT {MergeScriptHelper.OneStepRowSequenceMySql} x");

        Assert.That(batch, Is.EqualTo($"INSERT {MergeScriptHelper.RowSequenceMySql} x"));
    }

    [Test]
    public void BatchFor_LooksForTheTable_OnlyWhereTheClauseIsRebuilt()
    {
        Assert.Multiple(() =>
        {
            Assert.That(() => DataScript.BatchFor(On("8.0.12"), Platform.MySQL, Marked), Throws.InvalidOperationException.With.Message.Contains("`t`"),
                "a table that is not found, where JSON_TABLE stores a wrong value");
            Assert.That(DataScript.BatchFor(On("8.0.15"), Platform.MySQL, Marked), Is.EqualTo(Marked), "elsewhere the server names the missing table");
            Assert.That(DataScript.BatchFor(On("8.4.0"), Platform.MySQL, Marked), Is.EqualTo(Marked), "a server that reads the clause rightly gets it as written");
        });
    }

    private const string Marked = $"SELECT * FROM {MergeScriptHelper.TypedRowSourceOpenMySql}dA==*/JSON_TABLE(@j, '$[*]' COLUMNS (`b` BIGINT PATH '$.b')) AS jt{MergeScriptHelper.TypedRowSourceCloseMySql}";

    [TestCase("USE shop;\n", "shop")]
    [TestCase("-- USE other;\n/* USE other; */ use `a``b` ; SET @x = 'x; USE other;';\n", "a`b")]
    [TestCase("USE first; USE`second`;", "second")]
    [TestCase("SELECT 1 FROM x USE INDEX (i);", "current")]
    public void BatchFor_ReadsTheColumns_InTheDatabaseTheBatchUses(string before, string database)
    {
        var command = On("8.0.15");
        var asked = new System.Collections.Generic.List<object>();
        command.CreateParameter().Returns(_ =>
        {
            var parameter = Substitute.For<IDbDataParameter>();
            parameter.When(p => p.Value = Arg.Any<object>()).Do(ci => asked.Add(ci[0]));
            return parameter;
        });

        DataScript.BatchFor(command, Platform.MySQL, before + Marked);

        Assert.That(asked, Does.Contain(database).And.Contain("t"));
    }

    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    public void BatchFor_LeavesABatchOfAnotherEngineAsItIs(Platform platform) =>
        Assert.That(DataScript.BatchFor(On("16"), platform, MergeScriptHelper.OneStepRowSequenceMySql), Is.EqualTo(MergeScriptHelper.OneStepRowSequenceMySql));

    [Test]
    public void EndFailed_RollsBackWhatTheScriptOpened()
    {
        var command = On("8.4.0");
        var sent = new System.Collections.Generic.List<string>();
        command.When(c => c.ExecuteNonQuery()).Do(_ => sent.Add(command.CommandText));

        DataScript.EndFailed(command, Platform.MySQL, ["SELECT 1", MergeScriptHelper.ScriptTransactionMySql]);

        Assert.That(sent, Is.EqualTo(new[] { "ROLLBACK" }));
    }

    [Test]
    public void EndFailed_ThrowsNothing_WhenTheConnectionIsGone()
    {
        string[] batches = [MergeScriptHelper.ScriptTransactionMySql];
        var closed = On("8.4.0", ConnectionState.Closed);
        var broken = On("8.4.0");
        broken.ExecuteNonQuery().Returns(_ => throw new InvalidOperationException("Connection must be Open; current state is Closed"));
        var lost = On("8.4.0");
        lost.ExecuteNonQuery().Returns(_ => throw Substitute.For<DbException>());

        Assert.Multiple(() =>
        {
            foreach (var command in new[] { closed, broken, lost })
                Assert.DoesNotThrow(() => DataScript.EndFailed(command, Platform.MySQL, batches));
        });
        closed.DidNotReceive().ExecuteNonQuery();
    }
}
