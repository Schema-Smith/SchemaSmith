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

    private static IDbCommand On(string serverVersion, ConnectionState state = ConnectionState.Open, int postgreSql = 0, System.Func<object> other = null)
    {
        var command = Substitute.For<IDbCommand>();
        command.Parameters.Returns(Substitute.For<IDataParameterCollection>());
        command.Connection!.State.Returns(state);
        command.ExecuteScalar().Returns(_ => command.CommandText switch { "SELECT VERSION()" => serverVersion, "SELECT DATABASE()" => "current", "SHOW server_version_num" => $"{postgreSql}", _ => other?.Invoke() });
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

    // Those servers find no row by an index on the start of a column. A script can fill several tables, and the data and the comments may hold the same words.
    [TestCase("8.0.15", "`i``x`", true)]
    [TestCase("8.0.21", "`i``x`", true)]
    [TestCase("8.0.15", null, false)]
    [TestCase("8.0.22", "`i``x`", false)]
    [TestCase("9.7.4", "`i``x`", false)]
    [TestCase("10.6.28-MariaDB", "`i``x`", false)]
    public void BatchFor_KeepsAnIndexOnTheStartOfAColumnOutOfTheLookups_WhereItFindsNothing(string version, string indexes, bool kept)
    {
        var asked = new System.Collections.Generic.List<object>();
        var command = On(version, other: () => asked[^1] is "none" ? null : indexes);
        command.CreateParameter().Returns(_ =>
        {
            var parameter = Substitute.For<IDbDataParameter>();
            parameter.When(p => p.Value = Arg.Any<object>()).Do(ci => asked.Add(ci[0]));
            return parameter;
        });
        const string held = "SET @json_data = 'INSERT INTO `other` '; SET @j = 'it''s FROM `t` Target '; -- don't read `t` Target here\n";
        const string lookups = "UPDATE x STRAIGHT_JOIN `t` Target{0}\n ON 1; SELECT (SELECT 1 FROM `d`.`t` Target{0} WHERE 1), 2 FROM `my``t` Target{0} WHERE 1; SELECT 3 FROM `none` Target WHERE 1; UPDATE x JOIN `t` K{0} ON 1; INSERT INTO `t` (`b`) ";

        var batch = DataScript.BatchFor(command, Platform.MySQL, held + string.Format(lookups, "") + Marked);

        if (kept) Assert.That(asked.Take(8), Is.EqualTo(new[] { "current", "t", "d", "t", "current", "my`t", "current", "none" }), "each table once, in its own database");
        Assert.That(batch, Is.EqualTo(held + string.Format(lookups, kept ? " IGNORE INDEX (`i``x`)" : "") + Marked));
    }

    private sealed class ServerException(string message) : DbException(message);

    // The server quotes the text the script made fail, and calls it a DECIMAL.
    [TestCase(Platform.MySQL, "INSERT INTO `d`.`t``x` (`id`) SELECT 1;", "`d`.`t``x`")]
    [TestCase(Platform.MariaDb, "INSERT INTO `t` (`id`) SELECT 'INSERT INTO `other`';", "`t`")]
    [TestCase(Platform.MySQL, "INSERT INTO `t` (`id`) SELECT 1; INSERT INTO `u` (`id`) SELECT 1;", "a table")]
    public void ErrorOf_SaysTheRefusalOfTwoRowsWithOneKeyAsTheOtherEnginesDo(Platform platform, string inserts, string table)
    {
        var server = new ServerException("Truncated incorrect DECIMAL value: 'two rows of the data have the same key'");

        var told = DataScript.ErrorOf(server, platform, ["SELECT 1;", $"UPDATE x SET y = CAST('two rows of the data have the same key' AS DECIMAL); {inserts}"]);

        Assert.That(told.Message, Is.EqualTo($"Two rows of the data would change the same row of {table}. Name match columns that tell the rows apart, or give the table the rows of that key that the file has."));
        Assert.That(told.InnerException, Is.SameAs(server));
    }

    // These servers say it themselves, and not what to do about it.
    [TestCase(Platform.PostgreSQL, "21000: two rows of the data would change the same row of \"public\".\"t\"")]
    [TestCase(Platform.SqlServer, "Two rows of the data would change the same row of [dbo].[t].")]
    public void ErrorOf_SaysWhatToDoAboutTwoRowsWithOneKey(Platform platform, string message)
    {
        var server = new ServerException(message);

        var told = DataScript.ErrorOf(server, platform, ["SELECT 1;"]);

        Assert.That(told.Message, Does.StartWith(message).And.EndWith(". Name match columns that tell the rows apart, or give the table the rows of that key that the file has."));
        Assert.That(told.InnerException, Is.SameAs(server));
    }

    // The server calls it a number out of range.
    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void ErrorOf_SaysThatACharacterWouldBeLost(Platform platform)
    {
        var server = new ServerException("BIGINT value is out of range in '(9223372036854775807 + char_length(`jt`.`s`))'");

        var told = DataScript.ErrorOf(server, platform, ["SELECT 1;", "INSERT INTO `d`.`t` (`s`) SELECT IF(1, CAST(9223372036854775807 + CHAR_LENGTH(jt.`s`) AS CHAR), jt.`s`);"]);

        Assert.That(told.Message, Is.EqualTo("The text for `d`.`t` has a character that its column's character set does not have, and would be stored as another one."));
        Assert.That(told.InnerException, Is.SameAs(server));
    }

    [Test]
    public void ErrorOf_LeavesAnyOtherErrorAsItIs()
    {
        var other = new ServerException("Truncated incorrect DECIMAL value: 'abc'");

        Assert.That(DataScript.ErrorOf(other, Platform.MySQL, ["SELECT 1"]), Is.SameAs(other));
        Assert.That(DataScript.ErrorOf(other, Platform.PostgreSQL, ["SELECT 1"]), Is.SameAs(other));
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

    // How this release and earlier ones write the table a script fills, and the comparison its rows are found by.
    private static readonly object[] MergeForms =
    [
        new object[] { Platform.SqlServer, "DECLARE @v_json NVARCHAR(MAX) = N'~';\r\nMERGE INTO [s].[t]]x] AS Target\r\nUSING (\r\n  SELECT [id]\r\n    FROM OPENJSON(@v_json)\r\n    WITH (\r\n [id] INT)\r\n) AS Source\r\nON Source.[id] = Target.[id]\r\n WHEN NOT MATCHED BY SOURCE THEN\r\n   DELETE" },
        new object[] { Platform.SqlServer, "DECLARE @v_json NVARCHAR(MAX) = N'~';\r\nSELECT * INTO #v_ss_Source FROM (\r\n  SELECT [id]\r\n    FROM OPENJSON(@v_json)\r\n    WITH (\r\n [id] INT)\r\n) AS Source;\r\nDELETE Target FROM [s].[t]]x] AS Target\r\n WHERE NOT EXISTS (SELECT 1 FROM #v_ss_Source AS Source WHERE Source.[id] = Target.[id]);" },
        new object[] { Platform.PostgreSQL, "DO $$\nDECLARE\n  v_json JSON = '~';\nBEGIN\nMERGE INTO ONLY \"s\".\"t]x\" AS \"Target\"\nUSING (WITH my_tables(arr) AS (VALUES(v_json::JSON)) SELECT 1) AS \"Source\"\nON \"Source\".\"id\" = \"Target\".\"id\"\nEND $$;" },
        new object[] { Platform.PostgreSQL, "WITH my_tables(arr) AS (VALUES(v_json::JSON)) SELECT 1; DELETE FROM \"s\".\"t]x\" AS \"Target\" WHERE NOT EXISTS (SELECT 1 FROM (WITH my_tables(arr) AS (VALUES('~'::JSON)) SELECT 1) AS \"DeleteSource\"\n    WHERE \"DeleteSource\".\"id\" = \"Target\".\"id\");\nDELETE FROM \"s\".\"t]x\" AS \"Target\"" },
        new object[] { Platform.MySQL, "SET @json_data = '~';\nINSERT INTO `s`.`t]x` (`id`, `w`)\nSELECT jt.`id`, jt.`w` FROM JSON_TABLE(\n  @json_data,\n  '$[*]' COLUMNS (`id` INT PATH '$.id')) AS jt\nON DUPLICATE KEY UPDATE `w` = jt.`w`;\nINSERT INTO `_ss_merge_keys` (`id`) SELECT 1;\nDELETE Target FROM `s`.`t]x` Target\nLEFT JOIN `_ss_merge_keys` K\n  ON Target.`id` = K.`id`\nWHERE K.`id` IS NULL;" },
        new object[] { Platform.MySQL, "SET @json_data = '~';\nINSERT IGNORE INTO `s`.`t]x` (`id`, `w`)\nSELECT jt.`id`, jt.`w` FROM JSON_TABLE(\n  @json_data,\n  '$[*]' COLUMNS (`id` INT PATH '$.id')) AS jt;" },
        new object[] { Platform.MariaDb, "SET @json_data = '~';\nUPDATE JSON_TABLE(\n  @json_data,\n  '$[*]' COLUMNS (`id` INT PATH '$.id')) AS jt\nSTRAIGHT_JOIN `s`.`t]x` Target\n  ON CONVERT(Target.`id` USING utf8mb4) COLLATE utf8mb4_unicode_ci = CONVERT(jt.`id` USING utf8mb4) COLLATE utf8mb4_unicode_ci\n SET Target.`w` = jt.`w`;\nINSERT INTO `s`.`t]x` (`id`, `w`) SELECT 1;" },
    ];

    [TestCaseSource(nameof(MergeForms))]
    public void Check_RefusesARowWithoutItsKey_InEveryFormOfScript(Platform platform, string script)
    {
        List<(string, bool, bool)> table = [("id", true, true), ("w", true, false)];
        void Run(string data, bool preview) => DataScript.Check(OnTable(platform, table), platform, @"C:\p\Populate t.sql", [script.Replace("~", data)], preview);

        Assert.Multiple(() =>
        {
            foreach (var preview in new[] { true, false })
            {
                Assert.That(() => Run("[{\"id\":1,\"w\":2},{\"w\":3}]", preview),
                    Throws.TypeOf<DataException>().With.Message.EqualTo("The data in Populate t.sql has no value for 'id' (missing or null), which its rows are matched by and which cannot be NULL, in row 2. Generate the script again from the table. No row was changed."));
                Assert.That(() => Run("[{},{}]", preview), Throws.TypeOf<DataException>().With.Message.Contains("column").And.Message.EndsWith("No row was changed."));
                Assert.DoesNotThrow(() => Run("[{\"id\":1},{\"id\":3,\"w\":null}]", preview), "w is not what a row is found by");
                Assert.That(() => Run("[{\"w\":1},{\"w\":3}]", preview), platform.GetBasePlatform() == Platform.MySQL ? Throws.Nothing : Throws.TypeOf<DataException>().With.Message.Contains("'id' (missing or null)"), "the server fills id");
            }
        });
    }

    [Test]
    public void Check_WarnsOfRowsWithoutAColumn_WhereTheyCanBeRight([Values] bool deletes)
    {
        var script = ((string)((object[])MergeForms[0])[1]).Replace("~", "[{},{}]").Replace("Source.[id] = Target.[id]", "(Source.[id] = Target.[id] OR (Source.[id] IS NULL AND Target.[id] IS NULL))");
        if (!deletes) script = script.Replace(" WHEN NOT MATCHED BY SOURCE THEN\r\n   DELETE", "");

        var warnings = DataScript.Check(OnTable(Platform.SqlServer, [("id", false, false)]), Platform.SqlServer, "Populate t.sql", [script]);

        Assert.That(warnings, deletes ? Has.Count.EqualTo(1).And.Some.StartsWith("The data in Populate t.sql has no column in any of its rows") : Is.Empty);
    }

    private static IDbCommand OnTable(Platform platform, IReadOnlyList<(string Name, bool NotNull, bool Filled)> columns)
    {
        var command = Substitute.For<IDbCommand>();
        command.Parameters.Returns(Substitute.For<IDataParameterCollection>());
        command.ExecuteScalar().Returns(_ => command.CommandText switch
        {
            "SELECT VERSION()" => platform == Platform.MariaDb ? "10.6.28-MariaDB" : "8.0.36",
            "SHOW server_version_num" => "160000",
            { } sql when sql.Contains("GROUP_CONCAT") => "`id`",
            _ => 1
        });
        command.ExecuteReader().Returns(_ =>
        {
            var table = new DataTable();
            table.Columns.Add("name");
            table.Columns.Add("notnull", typeof(bool));
            table.Columns.Add("filled", typeof(bool));
            if (command.CommandText.Contains("GeneratedAlwaysType") || command.CommandText.Contains("attnotnull") || command.CommandText.Contains("'%auto_increment%'"))
                foreach (var (name, notNull, filled) in columns) table.Rows.Add(name, notNull, filled);
            return table.CreateDataReader();
        });
        return command;
    }

    private static string ScriptWithATime(string value, string type = "DATETIME") =>
        "SET @json_data = " + GeneratedScriptContent.MarkFor("t.tabledata", false, ["at"], []) + "'[{\"at\":\"" + value + "\"}]';\nINSERT INTO `t` (`at`) SELECT jt.`at` FROM JSON_TABLE(@json_data, '$[*]' COLUMNS (`at` " + type + " PATH '$.at')) AS jt;";

    private static string Sent(string serverVersion, string script, params (string Column, string Type)[] table)
    {
        var columns = new DataTable();
        columns.Columns.Add("n", typeof(string));
        columns.Columns.Add("t", typeof(string));
        foreach (var (column, type) in table) columns.Rows.Add(column, type);
        var command = On(serverVersion);
        command.ExecuteReader().Returns(_ => columns.CreateDataReader());
        return DataScript.BatchFor(command, Platform.MySQL, script);
    }

    [TestCase("10.6.20-MariaDB", "2026-12-31T10:00:00Z", "2026-12-31T10:00:00")]
    [TestCase("10.6.20-MariaDB", "2026-12-31 10:00:00.5 +00:00", "2026-12-31 10:00:00.5")]
    [TestCase("10.6.20-MariaDB", "2026-12-31Z", "2026-12-31")]
    [TestCase("10.6.20-MariaDB", "2026-12-31T10:00:00+01:00", null)]
    [TestCase("10.6.20-MariaDB", "2026-12-31", null)]
    [TestCase("8.0.18", "2026-12-31T10:00:00-00:00", "2026-12-31T10:00:00")]
    [TestCase("8.4.13", "2026-12-31T10:00:00+00:00", null)]
    [TestCase("8.4.13", "2026-12-31T10:00:00\\\\u005A", "2026-12-31T10:00:00")]
    public void AScriptForMySql_IsSentWithoutTheZoneOfAValueInUtc(string version, string value, string sent)
    {
        Assert.That(Sent(version, ScriptWithATime(value)), Is.EqualTo(ScriptWithATime(sent ?? value)));
        // A script of an earlier release can show no type. The column's own decides.
        string OldScript(string time) => $"SET @json_data = '[{{\"at\":\"{time}\",\"s\":\"it''s {value}\"}}]';\nINSERT INTO `t` (`at`, `s`) SELECT jt.`at`, jt.`s` FROM (SELECT JSON_UNQUOTE(JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].at'))) AS `at`) AS jt;";
        foreach (var type in new[] { "datetime", "timestamp" })
            Assert.That(Sent(version, OldScript(value), ("at", type), ("s", "text")), Is.EqualTo(OldScript(sent ?? value)), type);
        Assert.That(Sent(version, OldScript(value), ("at", "varchar"), ("s", "text")), Is.EqualTo(OldScript(value)));
    }

    [TestCase("N'[{\"at\":\"{0}\",\"s\":\"it''s\"}]'", "FROM OPENJSON(@v_json) WITH ( [at] datetime, [s] nvarchar(9) )")]
    [TestCase("N'<rows><row><c n=\"at\">{0}</c><c n=\"s\">it''s</c></row></rows>'", "SELECT Src.n.value(N'(c[@n=\"at\"]/text())[1]','NVARCHAR(50)') AS [at]")]
    public void AScriptForSqlServer_IsSentWithoutTheZeroOffsetOfADatetime(string data, string source)
    {
        string Script(string time) => $"DECLARE @v_data NVARCHAR(MAX) = {GeneratedScriptContent.MarkFor("t.tabledata", false, ["at", "s"], [])}{data.Replace("{0}", time)};\nINSERT INTO [dbo].[t] ([at]) {source};";
        string SentAs(string time)
        {
            var columns = new DataTable { Columns = { "n", "t" }, Rows = { { "at", "datetime" }, { "s", "nvarchar" } } };
            var command = On(null);
            command.ExecuteReader().Returns(_ => columns.CreateDataReader());
            return DataScript.BatchFor(command, Platform.SqlServer, Script(time));
        }

        Assert.That(SentAs("2026-12-31T10:00:00+00:00"), Is.EqualTo(Script("2026-12-31T10:00:00")));
        Assert.That(SentAs("2026-12-31T10:00:00+01:00"), Is.EqualTo(Script("2026-12-31T10:00:00+01:00")));
    }

    [TestCase("date", "2026-12-31T00:00:00+00:00", "2026-12-31T00:00:00")]
    [TestCase("date", "2026-12-31-00:00", "2026-12-31")]
    [TestCase("time", "10:00:00Z", "10:00:00")]
    [TestCase("time", "10:00+00:00", "10:00")]
    public void NoMySqlReadsAZoneForADateOrATime(string type, string value, string sent)
    {
        foreach (var version in new[] { "10.6.20-MariaDB", "8.4.13" })
            Assert.That(Sent(version, ScriptWithATime(value, type)), Is.EqualTo(ScriptWithATime(sent, type)), version);
    }

    // As DataTongs writes them for a DATETIME2(7) column; this release's script reads the row three times.
    [TestCase("DECLARE @v_json NVARCHAR(MAX) = N'[{\"id\":1,\"d\":\"2026-12-31T10:00:00+01:00\"}]';\r\nMERGE INTO [dbo].[t] AS Target\r\nUSING (\r\n  SELECT [id], [d]\r\n    FROM OPENJSON(@v_json)\r\n    WITH (\r\n           [id] int,\r\n           [d] datetime2(7)\r\n)\r\n) AS Source", true)]
    [TestCase("DECLARE @v_xml XML = N'<rows><row><c n=\"d\">2026-12-31T10:00:00+01:00</c></row></rows>';\r\nMERGE INTO [dbo].[t] AS Target\r\nUSING (\r\n  SELECT Src.n.value(N'(c[@n=\"d\"]/text())[1]','DATETIME2(7)') AS [d] FROM @v_xml.nodes('/rows/row') AS Src(n)\r\n) AS Source", false)]
    public void Check_ReadsTheTypeInASqlServerScriptOf2026_12(string script, bool refused)
    {
        void Check() => DataScript.Check(On(null), Platform.SqlServer, "t.sql", [script]);

        if (refused) Assert.That(Assert.Throws<DataException>(Check)!.Message, Does.Contain("has a time with an offset in column 'd', in row 1."));
        else Assert.DoesNotThrow(Check, "out of Xml the time is stored in UTC");
    }
}
