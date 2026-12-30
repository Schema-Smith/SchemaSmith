// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

[TestFixture]
public class GeneratedScriptContentTests
{
    private const string Path = @"C:\Package\Templates\Main\Table Data\Populate T1.sql";
    private static readonly string[] Columns = ["Id", "Name", "Shape"];

    private static void Check(Platform platform, params string[] batches) => GeneratedScriptContent.RefuseMisspelledKeys(platform, Path, batches);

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

    [Test]
    public void AScriptWithoutTheComment_IsNotRead() =>
        Assert.DoesNotThrow(() => Check(Platform.SqlServer, "DECLARE @v_json NVARCHAR(MAX) = N'[{\"id\":1}]';"));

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
