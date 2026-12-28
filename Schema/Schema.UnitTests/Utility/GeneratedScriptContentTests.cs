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

        Assert.That(refusal!.Message, Is.EqualTo($"{file} has the key 'NAME' in row 2, and the table's column is spelled 'Name'. This merge script reads a key only " +
                                                 "as its column is spelled, and would store NULL in column 'Name'. No row was changed. Spell the key 'Name'."));
    }

    [TestCase("[{\"Id\":1,\"shape.STSrid\":4326}]", "'shape.STSrid'")]
    [TestCase("[{\"Id\":1,\"Name\":\"a\",\"name\":\"b\"}]", "'name'")]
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
    [TestCase("[{\"Id\":1", TestName = "TextThatIsNotJson")]
    [TestCase("<rows><row>", TestName = "TextThatIsNotXml")]
    [TestCase("", TestName = "NoData")]
    public void NothingElseIsRefused(string data) =>
        Assert.DoesNotThrow(() => Check(Platform.SqlServer, $"= {Mark(true, "Id", "NAME")}N'{data}'"));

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

    [Test]
    public void AScriptSchemaQuenchBuildsItself_CarriesNoComment() =>
        Assert.That(GeneratedScriptContent.MarkFor(null, false, Columns, ["Id"]), Is.Empty);
}
