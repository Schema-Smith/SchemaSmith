// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

/// <summary>
/// Below 10.4.3 MariaDB shows a JSON column as LONGTEXT and delivery wrote a string's bare characters, which is not JSON. A file
/// written on such a server holds every value as a string of its text, and that must keep arriving as the value.
/// </summary>
[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class JsonColumnShownAsTextDeliveryTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "JsonShownAsText";

    [SetUp]
    public void NoTableYet()
    {
        if (VersionHelper.ParsePatchComparable(Scalar("SELECT VERSION()")?.ToString(), Platform.MariaDb) >= 100403)
            Assert.Ignore("From 10.4.3 the column's own check marks it as JSON.");
        DropIt();
    }

    [TearDown]
    public void DropIt() => Exec("DROP TABLE IF EXISTS jt_rows, jt_updates");

    [Test]
    public void AStringArrivesAsJson_AFileWrittenOnThisServerIsUnchanged_AndASecondDeliveryUpdatesNothing([Values("Json", "Xml")] string encoding)
    {
        WritePackage("");
        WriteFile("Tables", "jt_rows.json", $$"""
            { "Name": "jt_rows", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false }, { "Name": "doc", "DataType": "json", "Nullable": true }, { "Name": "plain", "DataType": "longtext", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "jt.tabledata", "MergeType": "Insert/Update", "ContentEncoding": "{{encoding}}" } }
            """);
        // What the file holds, and what the column must hold: a bare string as other servers write it, then values as this server's own file has them.
        (string File, string Stored)[] values = [("text", "\"text\""), ("say \"x\" café", "\"say \\\"x\\\" café\""), ("{\"a\":1.50}", "{\"a\":1.50}"), ("\"own\"", "\"own\""), ("1", "1"), ("true", "true"), ("\"1\"", "\"1\"")];
        WriteFile("", "jt.tabledata", encoding == "Xml"
            ? "<rows>" + string.Concat(values.Select((v, i) => $"<row><c n=\"id\">{i}</c><c n=\"doc\">{v.File}</c><c n=\"plain\">{v.File}</c></row>")) + "</rows>"
            : Newtonsoft.Json.JsonConvert.SerializeObject(values.Select((v, i) => new { id = i, doc = v.File, plain = v.File })));
        Deploy(deliverData: false);
        // The bare text an earlier delivery left.
        Exec("INSERT INTO jt_rows VALUES (0, 'text', 'text')");
        Exec("CREATE TABLE jt_updates (id INT NOT NULL)");
        Exec("CREATE TRIGGER jt_rows_u AFTER UPDATE ON jt_rows FOR EACH ROW INSERT INTO jt_updates VALUES (NEW.id)");

        var first = Deploy(expectSuccess: false, deliverData: true);
        var stored = Scalar("SELECT GROUP_CONCAT(doc ORDER BY id SEPARATOR ' | ') FROM jt_rows");
        var plain = Scalar("SELECT GROUP_CONCAT(plain ORDER BY id SEPARATOR ' | ') FROM jt_rows");
        var updates = Count("SELECT COUNT(*) FROM jt_updates");
        var second = Deploy(expectSuccess: false, deliverData: true);

        Assert.Multiple(() =>
        {
            Assert.That(first.Failure?.Error, Is.Null, "the first delivery failed");
            Assert.That(stored, Is.EqualTo(string.Join(" | ", values.Select(v => v.Stored))), "the JSON column");
            Assert.That(plain, Is.EqualTo(string.Join(" | ", values.Select(v => v.File))), "a text column keeps the characters it was given");
            Assert.That(updates, Is.EqualTo(1), "the row that held the bare text is corrected");
            Assert.That(second.Failure?.Error, Is.Null, "the second delivery failed");
            Assert.That(Count("SELECT COUNT(*) FROM jt_updates"), Is.EqualTo(updates), "the same file again updates nothing");
        });
    }
}
