// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using NSubstitute;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

[TestFixture]
public class GeneratedScriptContentTests
{
    private const string Path = @"C:\Package\Templates\Main\Table Data\Populate T1.sql";
    private static readonly string[] Columns = ["Id", "Name", "Shape"];

    private static void Check(Platform platform, params string[] batches) => GeneratedScriptContent.RefuseUndeliverable(platform, Path, batches);

    private static string Mark(bool tokenized = true, params string[] keys) => GeneratedScriptContent.MarkFor("T1.tabledata", tokenized, Columns, keys);

    [TestCase(true, "T1.tabledata")]
    [TestCase(false, "Populate T1.sql")]
    public void AKeyInAnotherCase_IsRefused_NamingTheKeyTheColumnTheRowAndTheFile(bool tokenized, string file)
    {
        var refusal = Assert.Throws<DataException>(() =>
            Check(Platform.SqlServer, "SELECT 1", $"DECLARE @v_json NVARCHAR(MAX) = {Mark(tokenized)}N'[{{\"Id\":1,\"Name\":\"a\"}},{{\"Id\":2,\"NAME\":\"it''s\"}}]';"));

        Assert.That(refusal!.Message, Is.EqualTo($"{file} has the key 'NAME' in row 2, and this merge script reads it only as 'Name', as the column was spelled when " +
                                                 "DataTongs wrote the script. Its value would not reach the table. No row was changed. Spell the key 'Name', or " +
                                                 "generate the script again if the column was renamed."));
    }

    [TestCase("[{\"Id\":1,\"shape.STSrid\":4326}]", "'shape.STSrid'")]
    [TestCase("[{\"Id\":1,\"Name\":\"a\",\"name\":\"b\"}]", "'name'")]
    [TestCase("[{\"\\u0069d\":1}]", "'id'")]
    [TestCase("  <rows><row><c n=\"id\">1</c></row></rows>", "'id'")]
    public void EveryKeyTheScriptReads_IsCompared(string data, string key)
    {
        Assert.That(() => Check(Platform.PostgreSQL, $"v_json JSON = {Mark()}'{data}';"), Throws.TypeOf<DataException>().With.Message.Contains(key));
    }

    // PostgreSQL before 17 deletes in a statement of its own, which holds the data a second time.
    [Test]
    public void EachCopyOfTheDataInAScript_IsCompared()
    {
        var script = $"v_json JSON = {Mark()}'[{{\"Id\":1}}]';\nDELETE ... {Mark()}'[{{\"id\":1}}]'::JSON";

        Assert.That(() => Check(Platform.PostgreSQL, script), Throws.TypeOf<DataException>().With.Message.Contains("'id'"));
    }

    [TestCase("[{\"Id\":1},{\"Id\":2,\"Name\":\"name\"}]", TestName = "AKeyLeftOut")]
    [TestCase("[{\"Id\":1,\"note\":\"x\"}]", TestName = "AKeyThatResemblesNoColumn")]
    [TestCase("[{\"Id\":1,\"Name\":{\"id\":1}}]", TestName = "AKeyInsideAValue")]
    [TestCase("[{\"Id\":1,\"NAME\":2}]", TestName = "AKeyDataTongsWroteForAnotherColumn")]
    [TestCase("[]", TestName = "NoRows")]
    [TestCase("<rows></rows>", TestName = "NoXmlRows")]
    public void NothingElseIsRefused(string data) =>
        Assert.DoesNotThrow(() => Check(Platform.SqlServer, $"= {Mark(true, "Id", "NAME")}N'{data}'"));

    // A script reads its file through a token, so the file can be replaced by anything after the script was written.
    [TestCase("{\"Id\":1}", "holds one Json object")]
    [TestCase("null", "holds null")]
    [TestCase("[{\"Id\":1", "not valid Json")]
    [TestCase("<rows><row>", "not valid Xml")]
    [TestCase("<table/>", "root element <table>")]
    [TestCase("", "is empty")]
    public void DataThatIsNotAListOfRows_IsRefused_NamingTheFile(string data, string says) =>
        Assert.That(() => Check(Platform.SqlServer, $"= {Mark()}N'{data}'"),
            Throws.TypeOf<DataException>().With.Message.StartsWith("T1.tabledata ").And.Message.Contains(says).And.Message.EndsWith("No row was changed."));

    // Data written in the script is in no content file, so the refusal names the script and does not speak of one.
    [TestCase(true, "{\"Id\":1}", "T1.tabledata holds one Json object; a Json content file is an array of objects, one for each row. A table without rows is written as []. No row was changed.")]
    [TestCase(false, "{\"Id\":1}", "The data in Populate T1.sql holds one Json object; it has to be an array of objects, one for each row. A table without rows is written as []. No row was changed.")]
    [TestCase(true, "<table/>", "T1.tabledata has the root element <table>; an Xml content file has the root <rows>, without a namespace, and in it only <row> elements that hold <c n=\"column\"> elements. A table without rows is written as <rows></rows>. No row was changed.")]
    [TestCase(false, "<table/>", "The data in Populate T1.sql has the root element <table>; it has to have the root <rows>, without a namespace, and in it only <row> elements that hold <c n=\"column\"> elements. A table without rows is written as <rows></rows>. No row was changed.")]
    [TestCase(true, "[{\"Id\":1,\"v\":5}]", "T1.tabledata has a value for column 'v', whose type money a delivery cannot write, in row 1. Remove the value from the file and set the column in a script. No row was changed.")]
    [TestCase(false, "[{\"Id\":1,\"v\":5}]", "The data in Populate T1.sql has a value for column 'v', whose type money a delivery cannot write, in row 1. Remove the value from the data and set the column in another script. No row was changed.")]
    public void ARefusal_SpeaksOfAContentFile_OnlyWhereThereIsOne(bool tokenized, string data, string says) =>
        Assert.That(() => Check(Platform.PostgreSQL, $"-- Column \"v\" skipped: money is not supported for data delivery\n= {Mark(tokenized)}'{data}'"),
            Throws.TypeOf<DataException>().With.Message.EqualTo(says));

    // The scripts of releases 2.0.0 to 2026.12.0 carry no comment. Each row is a declaration and a row source they wrote.
    private static readonly object[] ReleasedScripts =
    [
        new object[] { Platform.SqlServer, "DECLARE @v_json NVARCHAR(MAX) = '~';\nMERGE INTO t USING (\n  SELECT [Id]\n    FROM OPENJSON(@v_json)\n    WITH (\n [Id] INT)\n) AS Source" },
        new object[] { Platform.SqlServer, "DECLARE @v_json NVARCHAR(MAX) = N'~';\r\nMERGE INTO t USING (\r\n  SELECT [Id]\r\n    FROM OPENJSON(@v_json)\r\n    WITH (\r\n [Id] INT)\r\n) AS Source" },
        new object[] { Platform.SqlServer, "DECLARE @v_json NVARCHAR(MAX) = N'~';\r\nSELECT * INTO #v_ss_Source FROM (\r\n  SELECT [Id]\r\n    FROM OPENJSON(@v_json)\r\n    WITH (\r\n [Id] INT)\r\n) AS Source;" },
        new object[] { Platform.PostgreSQL, "DO $$\nDECLARE\n  v_json JSON = '~';\nBEGIN\nWITH my_tables(arr) AS (VALUES(v_json::JSON)) SELECT 1" },
        new object[] { Platform.MySQL, "SET @json_data = '~';\n\nINSERT INTO t SELECT * FROM JSON_TABLE(\n  @json_data,\n  '$[*]' COLUMNS (Id INT PATH '$.Id')) AS jt" },
        new object[] { Platform.MariaDb, "SET @json_data = '~';\n\nINSERT INTO t SELECT JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].Id')) FROM _ss_seq" },
    ];

    [TestCaseSource(nameof(ReleasedScripts))]
    public void AScriptOfAnEarlierRelease_IsRefusedForDataThatIsNotAListOfRows(Platform platform, string script)
    {
        Assert.Multiple(() =>
        {
            foreach (var wrong in new[] { "{\"Id\":1}", "null", "", "[{\"Id\":1}" })
                Assert.That(() => Check(platform, script.Replace("~", wrong)), Throws.TypeOf<DataException>().With.Message.StartsWith("The data in Populate T1.sql "), wrong);
            // It does not name its columns, so its keys are not compared.
            foreach (var right in new[] { "[]", "[{\"id\":1,\"Name\":\"it''s\"}]" })
                Assert.DoesNotThrow(() => Check(platform, script.Replace("~", right)), right);
        });
    }

    // Before PostgreSQL 17 the script deletes in a statement of its own, which holds the data a second time.
    [TestCase("[null]", "in row 1, a value that is not an object")]
    [TestCase("{\"Id\":1}", "holds one Json object")]
    [TestCase("null", "holds null")]
    [TestCase("{\"rows\":[{\"Id\":1}]}", "holds one Json object")]
    [TestCase("[{\"Id\":1,\"b\":\"0x1234\"}]", "binary column 'b' that is not Base64")]
    public void TheSecondCopyInAScriptOfAnEarlierRelease_IsReadToo(string second, string says)
    {
        static string Script(string copy) => "DO $$\nDECLARE\n  v_json JSON = '[{\"Id\":1}]';\nBEGIN\nMERGE INTO t USING (WITH my_tables(arr) AS (VALUES(v_json::JSON)) SELECT decode(elem ->> 'b', 'base64') AS \"b\") s;\nEND $$;\n\n" +
                                      $"DELETE FROM t WHERE NOT EXISTS (SELECT 1 FROM (WITH my_tables(arr) AS (VALUES('{copy}'::JSON))\n SELECT 1 FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem) AS \"DeleteSource\");";

        Assert.That(() => Check(Platform.PostgreSQL, Script(second)), Throws.TypeOf<DataException>().With.Message.Contains(says).And.Message.EndsWith("No row was changed."));
        Assert.DoesNotThrow(() => Check(Platform.PostgreSQL, Script("[{\"Id\":1,\"b\":\"AQID\"}]")));
    }

    [TestCase(Platform.SqlServer, "DECLARE @v_xml XML = '~';\nMERGE INTO t USING (SELECT 1 FROM @v_xml.nodes('/rows/row') AS Src(n)) AS Source")]
    // This release's form, from which somebody took the comment.
    [TestCase(Platform.SqlServer, "DECLARE @v_xml XML = CONVERT(XML, N'~', 1);\nMERGE INTO t USING (SELECT 1 FROM @v_xml.nodes('/rows/row') AS Src(n)) AS Source")]
    [TestCase(Platform.PostgreSQL, "DO $$ DECLARE\n  v_xml XML = XMLPARSE(DOCUMENT '~');\nBEGIN MERGE INTO t USING (SELECT x.* FROM xmltable('/rows/row' PASSING v_xml\n COLUMNS a int) AS x) s")]
    [TestCase(Platform.PostgreSQL, "MERGE INTO t USING (SELECT x.* FROM xmltable('/rows/row' PASSING XMLPARSE(DOCUMENT '~') COLUMNS a int) AS x) s")]
    public void AnXmlScriptOfAnEarlierRelease_IsRefusedForAnotherDocument(Platform platform, string script)
    {
        Assert.That(() => Check(platform, script.Replace("~", "<table><row/></table>")), Throws.TypeOf<DataException>().With.Message.Contains("root element <table>"));
        Assert.DoesNotThrow(() => Check(platform, script.Replace("~", "<rows><row><c n=\"Id\">1</c></row></rows>")));
    }

    // MySQL and MariaDB scripts are run statement by statement, so the data and the row source are in different batches.
    [Test]
    public void TheDataAndTheRowSource_MayBeInDifferentBatches() =>
        Assert.That(() => Check(Platform.MySQL, "SET @json_data = 'null'", "INSERT INTO t SELECT * FROM JSON_TABLE(@json_data, '$[*]' COLUMNS (a INT PATH '$.a')) AS jt"),
            Throws.TypeOf<DataException>());

    // Every release wrote the line. The value it leaves out did not reach the table, and the script said so only there.
    [TestCase(Platform.SqlServer, "-- Column [v] skipped: sql_variant is not supported for data delivery", true)]
    [TestCase(Platform.SqlServer, "-- Column [v] skipped: timestamp is not supported for data delivery", false)]
    [TestCase(Platform.PostgreSQL, "-- Column \"v\" skipped: money is not supported for data delivery", true)]
    public void AValueForAColumnTheScriptLeavesOut_IsRefused(Platform platform, string line, bool refused)
    {
        void Run(string data) => Check(platform, $"-- first line\n{line}\n= {Mark()}'{data}'");

        Assert.That(() => Run("[{\"Id\":1,\"v\":5}]"), refused ? Throws.TypeOf<DataException>().With.Message.Contains("has a value for column 'v'") : Throws.Nothing);
        Assert.DoesNotThrow(() => Run("[{\"Id\":1,\"v\":null}]"));
        Assert.DoesNotThrow(() => Check(platform, $"= {Mark()}'<rows><row><c n=\"Id\">1</c><c n=\"v\">\n{line}\n</c></row></rows>'"), "the line inside a row's text says nothing");
    }

    // The row source says which values it decodes: the first five as earlier releases wrote them, the last two as this one does.
    [TestCase(Platform.SqlServer, "= N'~'; OPENJSON(@v_json) WITH (\r\n           [b] VARBINARY(MAX),\r\n [t] INT)")]
    [TestCase(Platform.SqlServer, "= N'~'; OPENJSON(@v_json) WITH (\r\n           [b] binary(4),\r\n [t] int)")]
    [TestCase(Platform.SqlServer, "= N'~'; Src.n.value('xs:base64Binary((c[@n=\"b\"]/text())[1])','VARBINARY(MAX)') AS [b]")]
    [TestCase(Platform.PostgreSQL, "= '~'; SELECT decode(elem ->> 'b', 'base64') AS \"b\"")]
    [TestCase(Platform.PostgreSQL, "= '~'; SELECT decode(\"x\".\"b\", 'base64') AS \"b\"")]
    [TestCase(Platform.MySQL, "= '~'; SELECT FROM_BASE64(`b`)")]
    [TestCase(Platform.MariaDb, "= '~'; SELECT FROM_BASE64(jt.`b`)")]
    [TestCase(Platform.SqlServer, "= N'~'; Src.n.value(N'xs:base64Binary((c[@n=\"b\"])[1])','VARBINARY(MAX)') AS [b]")]
    public void AValueTheScriptDecodes_HasToBeBase64(Platform platform, string script)
    {
        script = script.Replace("= N'", $"= {Mark()}N'").Replace("= '", $"= {Mark()}'");

        Assert.That(() => Check(platform, script.Replace("~", "[{\"Id\":1,\"b\":\"0x1234\"}]")), Throws.TypeOf<DataException>().With.Message.Contains("binary column 'b' that is not Base64"));
        Assert.DoesNotThrow(() => Check(platform, script.Replace("~", "[{\"Id\":1,\"b\":\"AQID\",\"t\":\"0x1234\"}]")));
    }

    // What each engine's script finds its rows by: = as the scripts of earlier releases have it, and each form in which a NULL equals a NULL.
    [TestCase(Platform.SqlServer, "Source.[k] = Target.[k]", true)]
    [TestCase(Platform.SqlServer, "(Source.[k] = Target.[k] OR (Source.[k] IS NULL AND Target.[k] IS NULL))", false)]
    [TestCase(Platform.SqlServer, "(CAST(Source.[k] AS HIERARCHYID) = Target.[k] OR (CAST(Source.[k] AS HIERARCHYID) IS NULL AND Target.[k] IS NULL))", false)]
    [TestCase(Platform.PostgreSQL, "\"Source\".\"k\" = \"Target\".\"k\"", true)]
    [TestCase(Platform.PostgreSQL, "(\"Source\".\"k\" = \"Target\".\"k\" OR (\"Source\".\"k\" IS NULL AND \"Target\".\"k\" IS NULL))", false)]
    [TestCase(Platform.PostgreSQL, "ARRAY[\"Source\".\"k\"] = ARRAY[\"Target\".\"k\"]", false)]
    [TestCase(Platform.MySQL, "Target.`k` = jt.`k`", true)]
    [TestCase(Platform.MySQL, "Target.`k` <=> jt.`k`", false)]
    public void ARowWhoseKeyIsNull_IsRefused_WhereTheScriptComparesWithEquals(Platform platform, string match, bool refused)
    {
        var script = platform switch
        {
            Platform.SqlServer => $"DECLARE @v_json NVARCHAR(MAX) = N'~';\nMERGE INTO [dbo].[t] AS Target USING (SELECT [k] FROM OPENJSON(@v_json) WITH ([k] INT)) AS Source ON {match}",
            Platform.PostgreSQL => $"v_json JSON = '~';\nMERGE INTO ONLY \"public\".\"t\" AS \"Target\" USING (WITH my_tables(arr) AS (VALUES(v_json::JSON)) SELECT 1) AS \"Source\" ON {match}",
            _ => $"SET @json_data = '~';\nUPDATE JSON_TABLE(@json_data, '$[*]' COLUMNS (`k` INT PATH '$.k')) AS jt STRAIGHT_JOIN `t` Target\n  ON {match} SET x = 1;\nINSERT INTO `db`.`t` (`k`) SELECT 1"
        };
        void Run(string rows, bool nullable = true) => GeneratedScriptContent.RefuseUndeliverable(platform, Path, [script.Replace("~", rows)], command: ServerWith("k", nullable));

        Assert.DoesNotThrow(() => Run("[{\"k\":1,\"v\":1}]"), "every row has its key");
        Assert.That(() => Run("[{\"k\":1,\"v\":1},{\"k\":null,\"v\":2}]"), refused
            ? Throws.TypeOf<DataException>().With.Message.EqualTo("The data in Populate T1.sql has no value for 'k' (missing or null) in row 2, and the script finds a row by that column with a plain =, " +
                "which a NULL never equals: each run would store such a row again, or delete it and store it anew. No row was changed. Generate the script again with this release's DataTongs.")
            : Throws.Nothing);
        Assert.That(() => Run("[{\"k\":null,\"v\":2}]", nullable: false), refused || platform.GetBasePlatform() != Platform.MySQL ? Throws.TypeOf<DataException>().With.Message.Contains("which cannot be NULL") : Throws.Nothing);
    }

    // A server that has the table, with the one column named.
    private static IDbCommand ServerWith(string column, bool nullable)
    {
        var command = Substitute.For<IDbCommand>();
        command.ExecuteReader().Returns(_ =>
        {
            var reader = Substitute.For<IDataReader>();
            reader.Read().Returns(true, false);
            reader.GetString(0).Returns(column);
            reader.GetValue(1).Returns(!nullable);
            reader.GetValue(2).Returns(false);
            return reader;
        });
        command.ExecuteScalar().Returns("");
        return command;
    }

    // A script written by hand can use the same names for a document of its own.
    [TestCase(Platform.SqlServer, "DECLARE @v_json NVARCHAR(MAX) = N'{\"a\":1}'; SELECT JSON_VALUE(@v_json, '$.a')")]
    [TestCase(Platform.SqlServer, "DECLARE @v_json NVARCHAR(MAX) = N'{\"a\":1}'; SELECT * FROM OPENJSON(@v_json) WITH (a INT)")]
    [TestCase(Platform.PostgreSQL, "DO $$ DECLARE v_json JSON = '{\"a\":1}'; BEGIN PERFORM v_json->>'a'; END $$")]
    [TestCase(Platform.MySQL, "SET @json_data = '{\"a\":1}'; SELECT JSON_EXTRACT(@json_data, '$.a')")]
    public void AScriptWrittenByHand_IsNotRead(Platform platform, string script) => Assert.DoesNotThrow(() => Check(platform, script));

    // A row can hold the text of such a script.
    [Test]
    public void AScriptInsideTheData_IsNotTheData()
    {
        const string script = "DECLARE @v_json NVARCHAR(MAX) = N'[{\"Id\":1,\"Name\":\"DECLARE @v_json NVARCHAR(MAX) = N''null'';\"}]';\nMERGE INTO t USING (SELECT 1 FROM OPENJSON(@v_json)\nWITH (Id INT)) AS Source";

        Assert.DoesNotThrow(() => Check(Platform.SqlServer, script));
    }

    // A preview resolves no query token, so data that still holds one is not known yet.
    [TestCase("{{Rows}}", true, false)]
    [TestCase("[{\"Id\":{{NextId}}}]", true, false)]
    [TestCase("{{Rows}}", false, true)]
    [TestCase("null", true, true)]
    public void DataThatStillHoldsAToken_IsLeftToTheDeploy(string data, bool preview, bool refused) =>
        Assert.That(() => GeneratedScriptContent.RefuseUndeliverable(Platform.SqlServer, Path, [$"= {Mark()}N'{data}'"], preview),
            refused ? Throws.TypeOf<DataException>() : Throws.Nothing);

    [TestCase("{{Rows}}", "rows", false)]
    [TestCase("{{Rows}}", "Row", true)]
    [TestCase("{{Rows}}", null, true)]
    public void DataWithATokenThatNoQueryGivesItsValue_IsRefusedInAPreview(string data, string queryToken, bool refused) =>
        Assert.That(() => GeneratedScriptContent.RefuseUndeliverable(Platform.SqlServer, Path, [$"= {Mark()}N'{data}'"], preview: true, queryTokens: queryToken == null ? [] : [queryToken]),
            refused ? Throws.TypeOf<DataException>().With.Message.Contains("not valid Json") : Throws.Nothing);

    // Every backslash is doubled for the MySQL literal. Read as two, the escaped quote ends its value, the data is no longer
    // JSON, and the key after it goes unseen.
    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void AKeyAfterAnEscapedQuote_IsComparedInAMySqlLiteral(Platform platform) =>
        Assert.That(() => Check(platform, $"SET @json_data = {Mark()}'" + """[{"Name":"say \\"hi\\", it''s","id":1}]';"""),
            Throws.TypeOf<DataException>().With.Message.Contains("'id'"));

    // A generated column beside "Name" that is written, not delivered: its key is no misspelling, but only the data says so.
    [TestCase(false, "")]
    [TestCase(false, "Id,Name,name")]
    [TestCase(true, "")]
    public void AScriptAsDataTongsWritesIt_AcceptsItsOwnKeys(bool isXml, string declared)
    {
        var data = isXml ? "<rows><row><c n=\"Id\">1</c><c n=\"name\">a</c></row></rows>" : "[{\"Id\":1,\"name\":\"a\"}]";
        var mark = MergeScriptHelper.ContentMark("T1.tabledata", true, data, isXml, declared, Platform.PostgreSQL, Columns);

        Assert.DoesNotThrow(() => Check(Platform.PostgreSQL, $"= {mark}'{data}'"));
        Assert.That(() => Check(Platform.PostgreSQL, $"= {mark}'{data.Replace("Id", "ID")}'"), Throws.TypeOf<DataException>().With.Message.Contains("'ID'"));
    }

    [Test]
    public void AScriptSchemaQuenchBuildsItself_CarriesNoComment() =>
        Assert.That(GeneratedScriptContent.MarkFor(null, false, Columns, ["Id"]), Is.Empty);
}
