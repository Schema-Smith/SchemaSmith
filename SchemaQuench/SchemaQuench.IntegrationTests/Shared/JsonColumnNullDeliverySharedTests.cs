// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A JSON null delivered into a nullable JSON column arrives as SQL NULL, as current MySQL stores it. On MySQL 8.0.11-8.0.20
/// and on MariaDB every row source yields the JSON value null, which was stored as the document null. A JSON document, the
/// JSON string "null", false and 0 arrive unchanged beside it, and delivering the same payload again writes nothing (a
/// trigger counts every write). A NOT NULL JSON column given a JSON null keeps the outcome it had before.
/// </summary>
public abstract class JsonColumnNullDeliverySharedTests : ObjectScriptDeployFixture
{
    /// <summary>How the server spells the delivered values, read back as id:JSON_TYPE:text rows.</summary>
    protected abstract string ExpectedRows { get; }

    /// <summary>What a JSON null delivered into a NOT NULL JSON column leaves: the stored row as id:JSON_TYPE:text, or null
    /// when the delivery fails (then <see cref="ExpectedNotNullError"/> is part of the error).</summary>
    protected abstract string ExpectedNotNullRow { get; }

    protected virtual string ExpectedNotNullError => "Data delivery failed for 1 table(s): jn_notnull";

    /// <summary>The stored text of a JSON value, for comparison across engines.</summary>
    protected virtual string JsonText(string column) => $"CAST({column} AS CHAR)";

    protected virtual string SkipReason() => null;

    [SetUp]
    public void NoTablesYet()
    {
        if (SkipReason() is { } reason) Assert.Ignore(reason);
        DropThem();
    }

    [TearDown]
    public void DropThem()
    {
        Exec("DROP TABLE IF EXISTS jn_rows");
        Exec("DROP TABLE IF EXISTS jn_notnull");
        Exec("DROP TABLE IF EXISTS jn_writes");
    }

    [Test]
    public void AJsonNull_ArrivesAsSqlNull_OtherValuesUnchanged_AndASecondDeliveryWritesNothing()
    {
        WritePackageFor("jn_rows", "true",
            """[ { "id": 1, "j": null }, { "id": 2, "j": "null" }, { "id": 3, "j": false }, { "id": 4, "j": 0 }, { "id": 5, "j": { "a": 1 } }, { "id": 6, "j": "café \"x\"" } ]""");
        Deploy(deliverData: false);
        Exec("CREATE TABLE jn_writes (n INT NOT NULL)");
        Exec("INSERT INTO jn_writes VALUES (0)");
        foreach (var op in new[] { "INSERT", "UPDATE", "DELETE" })
            Exec($"CREATE TRIGGER jn_rows_{op.ToLowerInvariant()} AFTER {op} ON jn_rows FOR EACH ROW UPDATE jn_writes SET n = n + 1");

        var first = Deploy(expectSuccess: false, deliverData: true);
        Assert.That(first.Failure?.Error, Is.Null, "the first delivery failed: " + ErrorLines(first));
        var rows = ReadRows("jn_rows");
        var writes = Count("SELECT n FROM jn_writes");

        var second = Deploy(expectSuccess: false, deliverData: true);

        Assert.Multiple(() =>
        {
            Assert.That(rows, Is.EqualTo(ExpectedRows), "a JSON null is SQL NULL; the string \"null\", false, 0 and the document are kept");
            Assert.That(writes, Is.EqualTo(6), "setup: the trigger counted the first delivery's six inserts");
            Assert.That(second.Failure?.Error, Is.Null, "the second delivery failed: " + ErrorLines(second));
            Assert.That(Count("SELECT n FROM jn_writes"), Is.EqualTo(writes), "the same payload again writes nothing");
        });
    }

    [Test]
    public void AJsonNull_IntoANotNullJsonColumn_KeepsItsOutcome()
    {
        WritePackageFor("jn_notnull", "false", """[ { "id": 1, "j": null } ]""");
        Deploy(deliverData: false);

        var result = Deploy(expectSuccess: false, deliverData: true);

        var row = ReadRows("jn_notnull");
        TestContext.Out.WriteLine($"NOT NULL outcome: row={row ?? "<none>"}; error={result.Failure?.Error}");
        if (ExpectedNotNullRow == null)
            Assert.That(result.Failure?.Error, Does.Contain(ExpectedNotNullError), "the delivery fails as before");
        else
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Is.Null, "the delivery failed: " + ErrorLines(result));
                Assert.That(row, Is.EqualTo(ExpectedNotNullRow), "the column keeps the document null");
            });
    }

    // 2026.12.0 wrote a JSON value of some MariaDB columns as a string of its text. Such a string leaves the value it is the text of,
    // and because a real change to that string looks the same, the log says how many rows were left.
    [Test]
    public void AStringOfTheStoredValuesText_LeavesTheRow_AndTheLogCountsThem()
    {
        if (Platform != Schema.Domain.Platform.MariaDb) Assert.Ignore("Only MariaDB wrote such a file.");
        // More rows than one piece of the payload where the server has no JSON_TABLE.
        var more = string.Join("", Enumerable.Range(10, 700).Select(i => $", {{ \"id\": {i}, \"j\": \"{i}\" }}"));
        WritePackageFor("jn_rows", "true",
            "[ { \"id\": 1, \"j\": \"{\\\"a\\\": 1}\" }, { \"id\": 2, \"j\": \"\\\"x\\\"\" }, { \"id\": 3, \"j\": \"false\" }, { \"id\": 4, \"j\": \"plain\" }" + more + " ]");
        Deploy(deliverData: false);
        Exec("INSERT INTO jn_rows VALUES (1, '{\"a\": 1}'), (2, '\"x\"'), (3, 'true'), (4, '\"plain\"')" + string.Concat(Enumerable.Range(10, 700).Select(i => $", ({i}, '{i}')")));

        var held = Deploy(expectSuccess: false, deliverData: true);
        var rows = Scalar("SELECT GROUP_CONCAT(j ORDER BY id SEPARATOR ' | ') FROM jn_rows WHERE id < 10");
        var numbers = Count("SELECT COUNT(*) FROM jn_rows WHERE id >= 10 AND JSON_TYPE(j) = 'INTEGER'");
        WriteFile("", "jn_rows.tabledata", """[ { "id": 1, "j": { "a": 1 } }, { "id": 2, "j": "x" }, { "id": 3, "j": "false" }, { "id": 4, "j": "plain" } ]""");
        var right = Deploy(expectSuccess: false, deliverData: true);

        const string line = "holds as a string of its text";
        Assert.Multiple(() =>
        {
            Assert.That(held.Failure?.Error, Is.Null, "the delivery failed: " + ErrorLines(held));
            Assert.That(rows, Is.EqualTo("{\"a\": 1} | \"x\" | \"false\" | \"plain\""), "only the row whose value differs from the string's text is written");
            Assert.That(numbers, Is.EqualTo(700), "a number whose text the file holds stays a number");
            Assert.That(held.Log.Count(l => l?.Contains(line) == true), Is.EqualTo(1), "one line for the table: " + string.Join("\n", held.Log));
            Assert.That(held.Log.Any(l => l?.Contains("jn_rows: 702 rows keep a JSON value that the content file " + line) == true), Is.True, "the table and the rows left: " + string.Join("\n", held.Log.Where(l => l?.Contains(line) == true)));
            Assert.That(right.Failure?.Error, Is.Null, "the second delivery failed: " + ErrorLines(right));
            Assert.That(right.Log.Where(l => l?.Contains(line) == true), Is.Empty, "a file that holds the values themselves leaves nothing to say");
        });
    }

    private void WritePackageFor(string table, string nullable, string payload)
    {
        WritePackage("");
        WriteFile("Tables", $"{table}.json", $$"""
            { "Name": "{{table}}", "Columns": [
                { "Name": "id", "DataType": "int", "Nullable": false },
                { "Name": "j", "DataType": "json", "Nullable": {{nullable}} } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "{{table}}.tabledata", "MergeType": "Insert/Update/Delete" } }
            """);
        WriteFile("", $"{table}.tabledata", payload);
    }

    private string ReadRows(string table) =>
        Scalar($"SELECT GROUP_CONCAT(CONCAT(id, ':', COALESCE(JSON_TYPE(j), '<NULL>'), ':', COALESCE({JsonText("j")}, '<NULL>')) "
               + $"ORDER BY id SEPARATOR ' | ') FROM {table}") is string s ? s : null;

    private static string ErrorLines(DeployResult result) =>
        string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal)));
}
