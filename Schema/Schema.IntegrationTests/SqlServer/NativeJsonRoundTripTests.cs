// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Delivery;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.SqlServer;

// Does SQL Server 2025's native `json` type survive a round trip through the generic DataType
// passthrough? Certification, not a feature: the answer decides whether the type needs any work at all.
//
// SchemaSmith does not enumerate types. `DataType` is free text, so a `json` column deploys by simply
// being written down -- but extraction re-derives the type string from the catalog, and the shaping CASE
// in GenerateTableJson only special-cases CHAR/BINARY, NUMERIC/DECIMAL, DATETIME2, XML and
// UNIQUEIDENTIFIER. If `json` comes back as something else, an extracted package silently stops being
// the package that was deployed, and the next deploy sees drift forever.
//
// The type is 2025-only: it runs on the 2025 leg and Ignores below 2025, saying why.
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class NativeJsonRoundTripTests
{
    private IDbConnection _connection;
    private bool _is2025;

    // Uses the suite's already-kindled database rather than creating and kindling its own -- a private
    // database costs CREATE DATABASE, ~40 kindling scripts and a from-scratch ModifiedTableQuench plan
    // compile (plans cache per object PER DATABASE), and nothing here needs one: no compatibility level,
    // filegroup, CDC or change-tracking configuration. Isolation comes from the Json* object names,
    // dropped at both ends.
    //
    // The version probe has to keep its exact shape and ORDER: detect first, and return before touching
    // anything when the server is below 2025. `_is2025` is what [SetUp] Ignores on, so losing it makes
    // every test here fail against a 2022 instance instead of skipping. SERVERPROPERTY resolves from any
    // database, so running it on the suite connection is equivalent to running it on master.
    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform.SqlServer)
            .GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        _connection.Open();

        _is2025 = Scalar("SELECT CONVERT(INT, PARSENAME(CONVERT(VARCHAR(64), SERVERPROPERTY('ProductVersion')), 4))") >= 17;
        if (!_is2025) return;

        DropOwnObjects();
    }

    [SetUp]
    public void Require2025()
    {
        if (!_is2025)
            Assert.Ignore("The native json type is SQL Server 2025 (major 17) only; nothing here applies below it.");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        if (_connection == null) return;
        try
        {
            // Guarded on _is2025 for the same reason setup returns early: below 2025 this fixture
            // created nothing, so there is nothing to drop.
            if (_is2025) DropOwnObjects();
        }
        finally
        {
            _connection.Close();
            _connection.Dispose();
        }
    }

    // Everything this fixture creates, by its own names -- so sharing the suite database cannot leak
    // state into a sibling fixture or inherit it from one.
    private void DropOwnObjects()
    {
        Exec(@"IF OBJECT_ID('dbo.JsonDeploy', 'U') IS NOT NULL DROP TABLE dbo.JsonDeploy;
               IF OBJECT_ID('dbo.JsonExtract', 'U') IS NOT NULL DROP TABLE dbo.JsonExtract;
               IF OBJECT_ID('dbo.JsonIdempotent', 'U') IS NOT NULL DROP TABLE dbo.JsonIdempotent;
               IF OBJECT_ID('dbo.JsonDelivered', 'U') IS NOT NULL DROP TABLE dbo.JsonDelivered;
               DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName = 'JsonTest';");
    }

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private int Scalar(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        var r = cmd.ExecuteScalar();
        return r == null || r == DBNull.Value ? 0 : Convert.ToInt32(r);
    }

    private string ScalarString(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        return cmd.ExecuteScalar() as string ?? "";
    }

    /// <summary>
    /// Reads a whole FOR JSON result. SQL Server splits FOR JSON output into 2033-character chunks
    /// across rows, so ExecuteScalar returns only the first fragment -- literally "{" here, which is how
    /// this fixture first failed for a reason that had nothing to do with the json type.
    /// </summary>
    private string ReadAll(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        using var reader = cmd.ExecuteReader();
        var sb = new System.Text.StringBuilder();
        while (reader.Read())
            if (!reader.IsDBNull(0)) sb.Append(reader.GetString(0));
        return sb.ToString();
    }

    private void Deploy(string json)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = "EXEC SchemaSmith.TableQuench @ProductName = 'JsonTest', "
                          + $"@TableDefinitions = N'{json.Replace("'", "''")}'";
        cmd.ExecuteNonQuery();
    }

    private static string Package(string table) =>
        "[{ \"Schema\": \"[dbo]\", \"Name\": \"[" + table + "]\", \"Columns\": ["
        + " { \"Name\": \"[Id]\", \"DataType\": \"INT\", \"Nullable\": false },"
        + " { \"Name\": \"[Doc]\", \"DataType\": \"JSON\", \"Nullable\": true } ], \"Indexes\": ["
        + " { \"Name\": \"[PK_" + table + "]\", \"IndexColumns\": \"[Id]\", \"PrimaryKey\": true, \"Unique\": true } ] }]";

    [Test]
    public void ANativeJsonColumn_Deploys()
    {
        Deploy(Package("JsonDeploy"));

        Assert.That(ScalarString("SELECT t.name FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id "
                                 + "WHERE c.[object_id] = OBJECT_ID('dbo.JsonDeploy') AND c.name = 'Doc'"),
            Is.EqualTo("json").IgnoreCase,
            "the free-text DataType passthrough should deploy a native json column with no special "
            + "handling at all -- if this fails, the type needs real work rather than a certification");
    }

    [Test]
    public void ANativeJsonColumn_ExtractsAsJson_NotAsSomethingElse()
    {
        Deploy(Package("JsonExtract"));

        var extracted = ReadAll("EXEC SchemaSmith.GenerateTableJSON @p_Schema = 'dbo', @p_Table = 'JsonExtract'");

        Assert.That(extracted, Does.Contain("\"DataType\": \"json\"").IgnoreCase,
            "extraction re-derives the type string from the catalog rather than echoing what was "
            + "declared. If json comes back as anything else, every extracted package silently stops "
            + "being the package that was deployed.\nExtracted: " + extracted);
    }

    // The type has no equality operator, so an updating delivery failed on the comparison, for every row and every value.
    // An inserting one stored NULL for every object and array in a Json file. The third case is a document written as text.
    [TestCase("Json", """[{"Id":1,"Doc":"{\"a\": 1, \"b\":[1,2]}"},{"Id":2,"Doc":"[3]"},{"Id":3}]""", """[{"Id":1,"Doc":"{\"a\": 2}"},{"Id":2,"Doc":[ 3 ]},{"Id":3,"Doc":{}}]""")]
    [TestCase("Json", """[{"Id":1,"Doc":{"a": 1, "b":[1,2]}},{"Id":2,"Doc":[3]},{"Id":3}]""", """[{"Id":1,"Doc":{"a": 2}},{"Id":2,"Doc":[3]},{"Id":3,"Doc":{}}]""")]
    [TestCase("Xml", """<rows><row><c n="Id">1</c><c n="Doc">{"a": 1, "b":[1,2]}</c></row><row><c n="Id">2</c><c n="Doc">[3]</c></row><row><c n="Id">3</c></row></rows>""",
        """<rows><row><c n="Id">1</c><c n="Doc">{"a": 2}</c></row><row><c n="Id">2</c><c n="Doc">[3]</c></row><row><c n="Id">3</c><c n="Doc">{}</c></row></rows>""")]
    public void ANativeJsonColumn_TakesAnUpdatingDelivery(string encoding, string first, string changed)
    {
        Exec("""
            DROP TABLE IF EXISTS dbo.JsonDelivered;
            CREATE TABLE dbo.JsonDelivered (Id INT NOT NULL PRIMARY KEY, Doc json NULL, Version ROWVERSION);
            """);
        string[] Deliver(string data)
        {
            var before = ScalarString("SELECT STRING_AGG(CONVERT(VARCHAR(20), CAST(Version AS BIGINT)), ',') WITHIN GROUP (ORDER BY Id) FROM dbo.JsonDelivered").Split(',');
            using var cmd = _connection.CreateCommand();
            Exec(MergeScriptHelper.BuildMergeScript(Platform.SqlServer, cmd, "dbo", "JsonDelivered", data, "[Id]", mergeUpdate: true, mergeDelete: false,
                disableTriggers: false, tokenizeScripts: false, mergeFilter: null, contentEncoding: encoding));
            var after = ScalarString("SELECT STRING_AGG(CONVERT(VARCHAR(20), CAST(Version AS BIGINT)), ',') WITHIN GROUP (ORDER BY Id) FROM dbo.JsonDelivered").Split(',');
            return after.Except(before).ToArray();
        }
        string Rows() => ScalarString("SELECT STRING_AGG(COALESCE(CAST(Doc AS NVARCHAR(MAX)), '-'), ' ~ ') WITHIN GROUP (ORDER BY Id) FROM dbo.JsonDelivered");

        Deliver(first);
        Assert.That(Rows(), Is.EqualTo("""{"a":1,"b":[1,2]} ~ [3] ~ -"""));
        Assert.That(Deliver(first), Is.Empty, "a second delivery of the same rows updates none");
        Assert.That(Deliver(changed), Has.Length.EqualTo(2), "only the two rows that differ are updated");
        Assert.That(Rows(), Is.EqualTo("""{"a":2} ~ [3] ~ {}"""));
    }

    [TestCase("Json", """[{"Id":1,"Doc":{"a": 1}},{"Id":2,"Parent":1,"Doc":[3]}]""")]
    [TestCase("Xml", """<rows><row><c n="Id">1</c><c n="Doc">{"a": 1}</c></row><row><c n="Id">2</c><c n="Parent">1</c><c n="Doc">[3]</c></row></rows>""")]
    public void ANativeJsonColumn_ArrivesInATableThatReferencesItself(string encoding, string data)
    {
        Exec("""
            DROP TABLE IF EXISTS dbo.JsonDelivered;
            CREATE TABLE dbo.JsonDelivered (Id INT NOT NULL PRIMARY KEY, Parent INT NULL REFERENCES dbo.JsonDelivered (Id), Doc json NULL);
            """);
        using var cmd = _connection.CreateCommand();
        Exec(DeferredMergeBuilder.Build(new MergeScriptHelperAdapter(Platform.SqlServer), cmd, "SqlServer", "dbo", "JsonDelivered", data, "[Id]", false, ["Parent"], contentEncoding: encoding));
        Assert.That(ScalarString("SELECT STRING_AGG(COALESCE(CAST(Doc AS NVARCHAR(MAX)), '-'), ' ~ ') WITHIN GROUP (ORDER BY Id) FROM dbo.JsonDelivered"), Is.EqualTo("""{"a":1} ~ [3]"""));
    }

    [Test]
    public void ANativeJsonColumn_IsIdempotent_OnRedeploy()
    {
        // The assertion that actually matters. A type that deploys and extracts but does not COMPARE
        // equal produces a table that is altered on every single run -- green, silent, and permanent.
        Deploy(Package("JsonIdempotent"));
        var firstModify = ScalarString(
            "SELECT CONVERT(VARCHAR(40), modify_date, 121) FROM sys.tables WHERE name = 'JsonIdempotent'");

        Deploy(Package("JsonIdempotent"));
        var secondModify = ScalarString(
            "SELECT CONVERT(VARCHAR(40), modify_date, 121) FROM sys.tables WHERE name = 'JsonIdempotent'");

        Assert.That(secondModify, Is.EqualTo(firstModify),
            "an unchanged package must not touch the table. A changed modify_date means the column was "
            + "altered again, which is the signature of a type the drift comparison cannot match against "
            + "itself -- invisible in a green run and permanent.");
    }
}
