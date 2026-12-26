// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using Schema.DataAccess;
using Schema.Domain;
using System;
using System.Data.Common;
using System.IO;
using System.Linq;

using System.Collections.Generic;
using NUnit.Framework;
using Newtonsoft.Json.Linq;
using Schema.Utility;

namespace DataTongs.IntegrationTests.Shared;

/// <summary>
/// Shared end-to-end integration tests for DataTongs across the MySQL/MariaDb family.
/// Tests the complete workflow: extract -> generate script -> apply -> verify.
/// The MySQL and MariaDb subclasses supply the platform + fixture accessors; every
/// [Test] body here runs on both engines. Uses dynamically created test databases via FixtureSetup.
/// </summary>
public abstract class DataTongsEndToEndSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainDb { get; }
    protected abstract string MainConnectionString { get; }

    private IDbConnection _connection = null!;
    private global::DataTongs.DataTongs _dataTongs = null!;
    private string _testOutputDir = null!;
    private string _testDb = null!;

    // These end-to-end tests build the merge script via MergeScriptHelper with the modern JSON_TABLE row source
    // and EXECUTE it, so they need a target with native JSON_TABLE (MySQL 8.0 / MariaDB 10.6). The recursive-CTE
    // path for MariaDB 10.2-10.5 and the below-MySQL-8.0 skip are exercised by the SchemaQuench delivery tests.
    private int _serverVersionNum;
    // The version DataTongs passes when it writes a script: the source server's, so the row source fits it.
    private int DeliveryVersionNum => _serverVersionNum == int.MaxValue ? 0 : _serverVersionNum;
    private bool TargetHasNativeJsonTable => Platform == Platform.MySQL ? _serverVersionNum >= 800 : _serverVersionNum >= 1006;

    [SetUp]
    public void SetUp()
    {
        _testDb = MainDb;
        _connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        _connection.Open();
        using (var vcmd = _connection.CreateCommand())
        {
            vcmd.CommandText = "SELECT VERSION()";
            var vp = (vcmd.ExecuteScalar()?.ToString() ?? "").Split('.');
            _serverVersionNum = vp.Length >= 2 && int.TryParse(vp[0], out var mj) && int.TryParse(vp[1], out var mn) ? mj * 100 + mn : int.MaxValue;
        }
        _dataTongs = new global::DataTongs.DataTongs(Platform);
        _testOutputDir = Path.Combine(Path.GetTempPath(), $"DataTongsE2E_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testOutputDir);
    }

    [TearDown]
    public void TearDown()
    {
        _connection?.Close();
        _connection?.Dispose();

        if (Directory.Exists(_testOutputDir))
        {
            try { Directory.Delete(_testOutputDir, true); } catch { /* ignore */ }
        }
    }

    [Test]
    public void EndToEnd_ExtractAndReapply_DataMatches()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6); the CTE / gated paths are covered by the SchemaQuench delivery tests.");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_source_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_target_{Guid.NewGuid():N}".Substring(0, 30);

        try
        {
            // Create source table with test data
            command.CommandText = $@"
                CREATE TABLE `{_testDb}`.`{sourceTable}` (
                    id INT PRIMARY KEY,
                    code VARCHAR(20) NOT NULL,
                    name VARCHAR(100),
                    amount DECIMAL(10,2),
                    created_date DATE,
                    last_update TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                )";
            command.ExecuteNonQuery();

            command.CommandText = $@"
                INSERT INTO `{_testDb}`.`{sourceTable}` (id, code, name, amount, created_date) VALUES
                (1, 'A001', 'Item One', 100.50, '2024-01-15'),
                (2, 'A002', 'Item Two', 200.75, '2024-02-20'),
                (3, 'A003', 'Item Three', 300.00, '2024-03-25')";
            command.ExecuteNonQuery();

            // Create empty target table with same structure
            command.CommandText = $@"
                CREATE TABLE `{_testDb}`.`{targetTable}` (
                    id INT PRIMARY KEY,
                    code VARCHAR(20) NOT NULL,
                    name VARCHAR(100),
                    amount DECIMAL(10,2),
                    created_date DATE,
                    last_update TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                )";
            command.ExecuteNonQuery();

            // Extract data from source
            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, sourceTable);
            var keyColumns = MergeScriptHelper.GetKeyColumns(Platform, command, _testDb, sourceTable);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, sourceTable, keyColumns, null);

            // Write content file
            var contentFile = Path.Combine(_testOutputDir, $"{sourceTable}.tabledata");
            File.WriteAllText(contentFile, json);

            // Generate merge script for target table (Upsert: mergeUpdate=true, mergeDelete=false)
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, keyColumns,
                mergeUpdate: true, mergeDelete: false, disableTriggers: false,
                tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);

            // Write script file
            var scriptFile = Path.Combine(_testOutputDir, $"Populate {targetTable}.sql");
            File.WriteAllText(scriptFile, script);

            // Execute script against target table
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            // Verify data matches
            command.CommandText = $"SELECT COUNT(*) FROM `{_testDb}`.`{targetTable}`";
            var targetCount = Convert.ToInt32(command.ExecuteScalar());
            Assert.That(targetCount, Is.EqualTo(3));

            // Verify specific values
            command.CommandText = $"SELECT code, name, amount FROM `{_testDb}`.`{targetTable}` WHERE id = 1";
            using var reader = command.ExecuteReader();
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetString(0), Is.EqualTo("A001"));
            Assert.That(reader.GetString(1), Is.EqualTo("Item One"));
            Assert.That(reader.GetDecimal(2), Is.EqualTo(100.50m));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{sourceTable}`";
            command.ExecuteNonQuery();
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{targetTable}`";
            command.ExecuteNonQuery();
        }
    }

    // #390: the test that would have caught it. An "extraction succeeded" assertion is not enough --
    // the bug was that the default (tokenized) merge script referenced a {{key}} placeholder with no
    // resolvable ScriptTokens entry anywhere in the package, so the script itself was never
    // deployable even though extraction reported success. This proves the token DataTongs embeds
    // actually resolves, through the real resolver (SqlScript.TokenReplace -- the same method
    // SqlScript.Load calls after resolving a <*File*> ScriptTokens entry) and actually deploys,
    // landing the same data the non-tokenized path lands in EndToEnd_ExtractAndReapply_DataMatches.
    [Test]
    public void EndToEnd_TokenizedScript_TokenResolvesAndDeploys_MatchingNonTokenizedPath()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6); the CTE / gated paths are covered by the SchemaQuench delivery tests.");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_tok_source_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_tok_target_{Guid.NewGuid():N}".Substring(0, 30);

        try
        {
            command.CommandText = $@"
                CREATE TABLE `{_testDb}`.`{sourceTable}` (
                    id INT PRIMARY KEY,
                    code VARCHAR(20) NOT NULL
                )";
            command.ExecuteNonQuery();

            command.CommandText = $@"
                INSERT INTO `{_testDb}`.`{sourceTable}` (id, code) VALUES
                (1, 'A001'), (2, 'A002'), (3, 'A003')";
            command.ExecuteNonQuery();

            command.CommandText = $@"
                CREATE TABLE `{_testDb}`.`{targetTable}` (
                    id INT PRIMARY KEY,
                    code VARCHAR(20) NOT NULL
                )";
            command.ExecuteNonQuery();

            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, sourceTable);
            var keyColumns = MergeScriptHelper.GetKeyColumns(Platform, command, _testDb, sourceTable);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, sourceTable, keyColumns, null);

            // DataTongs writes the content file under this exact name -- MySQL has no schema concept,
            // so the key is unqualified and unencoded here (no characters FileNameEncoder would touch).
            var contentFileToken = $"{targetTable}.tabledata";
            var contentFile = Path.Join(_testOutputDir, contentFileToken);
            File.WriteAllText(contentFile, json);

            // Same call DataTongs makes: tokenizeScripts:true, passing the exact key alongside the
            // .tabledata filename so they can never disagree (#390's fix).
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, keyColumns,
                mergeUpdate: true, mergeDelete: false, disableTriggers: false,
                tokenizeScripts: true, mergeFilter: null, contentFileToken: contentFileToken, mySqlServerVersionNum: DeliveryVersionNum);

            Assert.That(script, Does.Contain($"{{{{{contentFileToken}}}}}"),
                "The script must embed the same key the content file was written under.");

            // Resolve the token through the real resolver -- the same SqlScript.TokenReplace method
            // SqlScript.Load calls once TokenHelper.ResolveFileTokens has read the <*File*> path. This
            // is the substitution a real deploy performs; skipping it (as --Validate does) is exactly
            // what let #390 ship.
            var resolvedScript = Schema.Domain.SqlScript.TokenReplace(script,
                new List<KeyValuePair<string, string>> { new(contentFileToken, File.ReadAllText(contentFile)) },
                Platform);

            Assert.That(resolvedScript, Does.Not.Contain("{{" + contentFileToken + "}}"),
                "The token must be fully resolved before execution.");

            foreach (var batch in resolvedScript.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            command.CommandText = $"SELECT COUNT(*) FROM `{_testDb}`.`{targetTable}`";
            var targetCount = Convert.ToInt32(command.ExecuteScalar());
            Assert.That(targetCount, Is.EqualTo(3));

            command.CommandText = $"SELECT code FROM `{_testDb}`.`{targetTable}` WHERE id = 1";
            using var reader = command.ExecuteReader();
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetString(0), Is.EqualTo("A001"));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{sourceTable}`";
            command.ExecuteNonQuery();
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{targetTable}`";
            command.ExecuteNonQuery();
        }
    }

    [Test]
    public void EndToEnd_ContentFileCanBeConsumedBySchemaQuench()
    {
        // This test verifies that content files generated by DataTongs
        // are in the correct format for SchemaQuench table data delivery
        using var command = _connection.CreateCommand();

        // Extract country data (small table)
        var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, "country");
        var keyColumns = MergeScriptHelper.GetKeyColumns(Platform, command, _testDb, "country");
        var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, "country", keyColumns, "country_id <= 5");

        // Write content file
        var contentFile = Path.Combine(_testOutputDir, "country.tabledata");
        File.WriteAllText(contentFile, FormatJson(json));

        // Verify file format is compatible with SchemaQuench
        var content = File.ReadAllText(contentFile);

        // Must be valid JSON array
        Assert.That(content.Trim(), Does.StartWith("["));
        Assert.That(content.Trim(), Does.EndWith("]"));

        // Must contain expected columns
        Assert.That(content, Does.Contain("\"country_id\""));
        Assert.That(content, Does.Contain("\"country\""));
        Assert.That(content, Does.Contain("\"last_update\""));

        // Verify it can be parsed and used in MergeScriptHelper (Upsert: mergeUpdate=true, mergeDelete=false)
        string Build() => MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, "country", json, keyColumns,
            mergeUpdate: true, mergeDelete: false, disableTriggers: false,
            tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
        if (Platform == Platform.MySQL && _serverVersionNum < 800)
        {
            Assert.That(() => Build(), Throws.TypeOf<NotSupportedException>().With.Message.Contains("JSON_TABLE"));
            return;
        }
        var script = Build();
        Assert.That(script, Is.Not.Empty);
        Assert.That(script, Does.Contain("INSERT INTO"));
    }

    [Test]
    public void EndToEnd_RoundTrip_PreservesDecimalPrecision()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6); the CTE / gated paths are covered by the SchemaQuench delivery tests.");
        using var command = _connection.CreateCommand();
        var tableName = $"_e2e_decimal_{Guid.NewGuid():N}".Substring(0, 30);

        try
        {
            // Create table with precise decimals
            command.CommandText = $@"
                CREATE TABLE `{_testDb}`.`{tableName}` (
                    id INT PRIMARY KEY,
                    price DECIMAL(10,4) NOT NULL,
                    quantity DECIMAL(15,6),
                    wide DECIMAL(38,18)
                )";
            command.ExecuteNonQuery();

            command.CommandText = $@"
                INSERT INTO `{_testDb}`.`{tableName}` VALUES
                (1, 123.4567, 9999.123456, 12345678901234567890.123456789012345678),
                (2, 0.0001, 0.000001, NULL)";
            command.ExecuteNonQuery();

            // Extract
            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, tableName);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, tableName, "`id`", null);

            // The file as written must carry the digits for a plain JSON_TABLE read, which is all a tokenized script does.
            command.CommandText = "SELECT CAST(d AS CHAR) FROM JSON_TABLE(@p, '$[*]' COLUMNS (id INT PATH '$.id', d DECIMAL(38,18) PATH '$.wide')) jt WHERE id = 1";
            var payload = command.CreateParameter();
            payload.ParameterName = "@p";
            payload.Value = json;
            command.Parameters.Add(payload);
            Assert.That(command.ExecuteScalar()?.ToString(), Is.EqualTo("12345678901234567890.123456789012345678"),
                "the extracted file must carry a wide DECIMAL losslessly: " + json);
            command.Parameters.Clear();

            // Clear and re-insert via script (Insert: mergeUpdate=false, mergeDelete=false)
            command.CommandText = $"DELETE FROM `{_testDb}`.`{tableName}`";
            command.ExecuteNonQuery();

            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, tableName, json, "`id`",
                mergeUpdate: false, mergeDelete: false, disableTriggers: false,
                tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);

            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            // Verify precision preserved
            command.CommandText = $"SELECT price, quantity FROM `{_testDb}`.`{tableName}` WHERE id = 1";
            using var reader = command.ExecuteReader();
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetDecimal(0), Is.EqualTo(123.4567m));
            Assert.That(reader.GetDecimal(1), Is.EqualTo(9999.123456m));
            reader.Close();

            // More digits than a double carries: MySQL's JSON parser rounds a JSON number to one.
            command.CommandText = $"SELECT CAST(wide AS CHAR) FROM `{_testDb}`.`{tableName}` WHERE id = 1";
            Assert.That(command.ExecuteScalar()?.ToString(), Is.EqualTo("12345678901234567890.123456789012345678"));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{tableName}`";
            command.ExecuteNonQuery();
        }
    }

    [Test]
    public void EndToEnd_RoundTrip_PreservesDateFormats()
    {
        using var command = _connection.CreateCommand();
        var tableName = $"_e2e_date_{Guid.NewGuid():N}".Substring(0, 30);

        try
        {
            // Create table with various date types
            command.CommandText = $@"
                CREATE TABLE `{_testDb}`.`{tableName}` (
                    id INT PRIMARY KEY,
                    date_only DATE,
                    datetime_val DATETIME,
                    time_only TIME
                )";
            command.ExecuteNonQuery();

            command.CommandText = $@"
                INSERT INTO `{_testDb}`.`{tableName}` VALUES
                (1, '2024-06-15', '2024-06-15 14:30:45', '14:30:45')";
            command.ExecuteNonQuery();

            // Extract
            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, tableName);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, tableName, "`id`", null);

            // Verify JSON contains properly formatted dates
            Assert.That(json, Does.Contain("2024-06-15"));
            Assert.That(json, Does.Contain("14:30:45"));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{tableName}`";
            command.ExecuteNonQuery();
        }
    }

    [Test]
    public void EndToEnd_RoundTrip_HandlesNullValues()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6); the CTE / gated paths are covered by the SchemaQuench delivery tests.");
        using var command = _connection.CreateCommand();
        var tableName = $"_e2e_null_{Guid.NewGuid():N}".Substring(0, 30);

        try
        {
            // Create table with nullable columns
            command.CommandText = $@"
                CREATE TABLE `{_testDb}`.`{tableName}` (
                    id INT PRIMARY KEY,
                    optional_text VARCHAR(100),
                    optional_number INT,
                    optional_date DATE
                )";
            command.ExecuteNonQuery();

            command.CommandText = $@"
                INSERT INTO `{_testDb}`.`{tableName}` VALUES
                (1, 'has value', 42, '2024-01-01'),
                (2, NULL, NULL, NULL)";
            command.ExecuteNonQuery();

            // Extract
            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, tableName);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, tableName, "`id`", null);

            // Clear and re-insert (Insert: mergeUpdate=false, mergeDelete=false)
            command.CommandText = $"DELETE FROM `{_testDb}`.`{tableName}`";
            command.ExecuteNonQuery();

            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, tableName, json, "`id`",
                mergeUpdate: false, mergeDelete: false, disableTriggers: false,
                tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);

            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            // Verify nulls preserved
            command.CommandText = $"SELECT optional_text, optional_number FROM `{_testDb}`.`{tableName}` WHERE id = 2";
            using var reader = command.ExecuteReader();
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.IsDBNull(0), Is.True);
            Assert.That(reader.IsDBNull(1), Is.True);
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{tableName}`";
            command.ExecuteNonQuery();
        }
    }

    // Values JSON_TABLE used to read through the wrong type, each lost without an error: an unsigned integer past the
    // signed range (NULL), text and blobs over 64 KB (NULL, or truncated), a geometry collection (NULL -- MySQL 8 calls
    // it geomcollection), and BIT, whose digits' characters MariaDB stored. Delivered values are compared with the source.
    [Test]
    public void EndToEnd_RoundTrip_PreservesUnsignedLongTextBlobGeometryCollectionAndBit()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_types_s_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_types_t_{Guid.NewGuid():N}".Substring(0, 30);
        const string columns = "id INT PRIMARY KEY, u BIGINT UNSIGNED NULL, big LONGTEXT NULL, bl LONGBLOB NULL, "
                               + "gc GEOMETRYCOLLECTION NULL, b8 BIT(8) NULL, b1 BIT(1) NULL";
        try
        {
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{sourceTable}` ({columns})";
            command.ExecuteNonQuery();
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{targetTable}` ({columns})";
            command.ExecuteNonQuery();
            command.CommandText = $"INSERT INTO `{_testDb}`.`{sourceTable}` VALUES (1, 18446744073709551615, REPEAT('x', 100000), "
                                  + "REPEAT('y', 70000), ST_GeomFromText('GEOMETRYCOLLECTION(POINT(1 2),LINESTRING(0 0,1 1))'), b'00000101', b'0')";
            command.ExecuteNonQuery();

            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, sourceTable);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, sourceTable, "`id`", null);
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, "`id`",
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            command.CommandText = $@"SELECT CONCAT_WS(',',
                   IF(d.u <=> s.u, NULL, 'u'), IF(d.big <=> s.big, NULL, 'big'), IF(d.bl <=> s.bl, NULL, 'bl'),
                   IF(ST_AsText(d.gc) <=> ST_AsText(s.gc), NULL, 'gc'), IF(d.b8 <=> s.b8, NULL, 'b8'), IF(d.b1 <=> s.b1, NULL, 'b1'))
                FROM `{_testDb}`.`{sourceTable}` s LEFT JOIN `{_testDb}`.`{targetTable}` d ON d.id = s.id";
            Assert.That(Convert.ToString(command.ExecuteScalar()), Is.Empty,
                "every column must arrive equal to its source; the list names the ones that did not");
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{sourceTable}`";
            command.ExecuteNonQuery();
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{targetTable}`";
            command.ExecuteNonQuery();
        }
    }

    // A VECTOR (MySQL 9, MariaDB 11.7) failed extraction on MySQL (1210) and was written as mangled bytes on MariaDB. The
    // engines' text form keeps six significant digits, so the bytes travel as base64 and must arrive identical: 0.123456789
    // is a float32 the text form would change.
    [Test]
    public void EndToEnd_RoundTrip_VectorArrivesWithItsExactBytes()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_vec_s_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_vec_t_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            try
            {
                command.CommandText = $"CREATE TABLE `{_testDb}`.`{sourceTable}` (id INT PRIMARY KEY, e VECTOR(3) NULL)";
                command.ExecuteNonQuery();
            }
            catch (DbException)
            {
                Assert.Ignore("VECTOR arrived in MySQL 9.0 and MariaDB 11.7.");
            }
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{targetTable}` (id INT PRIMARY KEY, e VECTOR(3) NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"INSERT INTO `{_testDb}`.`{sourceTable}` VALUES (1, UNHEX('EAD6FC3D0000804B0000C0BF')), (2, NULL)";
            command.ExecuteNonQuery();

            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, sourceTable);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, sourceTable, "`id`", null);
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, "`id`",
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            command.CommandText = $@"SELECT GROUP_CONCAT(s.id) FROM `{_testDb}`.`{sourceTable}` s LEFT JOIN `{_testDb}`.`{targetTable}` d ON d.id = s.id
                WHERE d.id IS NULL OR NOT (HEX(d.e) <=> HEX(s.e))";
            Assert.That(Convert.ToString(command.ExecuteScalar()), Is.Empty,
                "every vector must arrive with its source's bytes; the list names the rows that did not. Extracted: " + json);

            // Delivering the same file again changes nothing.
            command.CommandText = $"SELECT COUNT(*) FROM `{_testDb}`.`{targetTable}`";
            Assert.That(Convert.ToInt32(command.ExecuteScalar()), Is.EqualTo(2));
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }
            command.CommandText = $"SELECT COUNT(*) FROM `{_testDb}`.`{targetTable}` WHERE HEX(e) = 'EAD6FC3D0000804B0000C0BF'";
            Assert.That(Convert.ToInt32(command.ExecuteScalar()), Is.EqualTo(1), "a second delivery leaves the vector as it is");
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{sourceTable}`";
            command.ExecuteNonQuery();
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{targetTable}`";
            command.ExecuteNonQuery();
        }
    }

    // MariaDB's JSON_OBJECT writes a ZEROFILL number with its padding (MDEV-30962): {"n": 00007}, which is not JSON, so
    // DataTongs wrote a file delivery could not parse. Extracted and delivered here; the value must arrive as 7.
    [Test]
    public void EndToEnd_RoundTrip_ZeroFillColumn()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_zf_s_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_zf_t_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{sourceTable}` (id INT PRIMARY KEY, n INT(5) UNSIGNED ZEROFILL NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{targetTable}` (id INT PRIMARY KEY, n INT(5) UNSIGNED ZEROFILL NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"INSERT INTO `{_testDb}`.`{sourceTable}` VALUES (1, 7)";
            command.ExecuteNonQuery();

            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, sourceTable);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, sourceTable, "`id`", null);
            Assert.DoesNotThrow(() => JsonText.ParseArray(json), "the extracted file must be valid JSON: " + json);
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, "`id`",
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            command.CommandText = $"SELECT n + 0 FROM `{_testDb}`.`{targetTable}` WHERE id = 1";
            Assert.That(Convert.ToInt64(command.ExecuteScalar()), Is.EqualTo(7));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{sourceTable}`";
            command.ExecuteNonQuery();
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{targetTable}`";
            command.ExecuteNonQuery();
        }
    }

    // MariaDB's JSON_OBJECT writes the year 0 as 0000, which is not JSON, so DataTongs wrote a file delivery could not parse. MySQL 5.7
    // and early 8.0 write any year as "base64:type13:...".
    // It must go as the number: a YEAR column reads the text '0' as 2000.
    [Test]
    public void EndToEnd_RoundTrip_YearColumn()
    {
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_yr_s_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_yr_t_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{sourceTable}` (id INT PRIMARY KEY, n YEAR NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{targetTable}` (id INT PRIMARY KEY, n YEAR NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"INSERT INTO `{_testDb}`.`{sourceTable}` VALUES (1, 0), (2, 1901), (3, 2155), (4, NULL), (5, 2000)";
            command.ExecuteNonQuery();

            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, sourceTable);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, sourceTable, "`id`", null);
            Assert.DoesNotThrow(() => JsonText.ParseArray(json), "the extracted file must be valid JSON: " + json);
            Assert.That(json.Replace(" ", ""), Does.Match("\"n\":0[,}]"));
            if (!TargetHasNativeJsonTable)
                Assert.Ignore("Extracted as JSON. Delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, "`id`",
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            command.CommandText = $"SELECT GROUP_CONCAT(COALESCE(n + 0, 'NULL') ORDER BY id) FROM `{_testDb}`.`{targetTable}`";
            Assert.That(command.ExecuteScalar()?.ToString(), Is.EqualTo("0,1901,2155,NULL,2000"));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{sourceTable}`";
            command.ExecuteNonQuery();
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{targetTable}`";
            command.ExecuteNonQuery();
        }
    }

    // MariaDB's JSON_ARRAYAGG is cut off at group_concat_max_len (1 MiB by default) with only a warning, so a table whose
    // extracted JSON passed 1 MiB was written unterminated and delivery failed parsing it. 1,200 rows of 1,000 characters.
    [Test]
    public void EndToEnd_RoundTrip_ExtractionOverOneMebibyte()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_big_s_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_big_t_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{sourceTable}` (id INT PRIMARY KEY, v TEXT NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{targetTable}` (id INT PRIMARY KEY, v TEXT NULL)";
            command.ExecuteNonQuery();
            const string digits = "SELECT 0 n UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4 "
                                  + "UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9";
            command.CommandText = $"INSERT INTO `{_testDb}`.`{sourceTable}` (id, v) SELECT h.n * 100 + t.n * 10 + o.n, REPEAT('x', 1000) "
                                  + $"FROM ({digits} UNION ALL SELECT 10 UNION ALL SELECT 11) h CROSS JOIN ({digits}) t CROSS JOIN ({digits}) o";
            command.ExecuteNonQuery();

            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, sourceTable);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, sourceTable, "`id`", null);
            Assert.That(json.Length, Is.GreaterThan(1048576), "the extract must pass 1 MiB for this to test anything");
            Assert.That(JsonText.ParseArray(json).Count, Is.EqualTo(1200), "the extracted file must be complete, valid JSON");
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, "`id`",
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }
            command.CommandText = $"SELECT COUNT(*) FROM `{_testDb}`.`{targetTable}` WHERE CHAR_LENGTH(v) = 1000";
            Assert.That(Convert.ToInt32(command.ExecuteScalar()), Is.EqualTo(1200));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{sourceTable}`";
            command.ExecuteNonQuery();
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{targetTable}`";
            command.ExecuteNonQuery();
        }
    }

    // The rows were aggregated on the server, and an aggregate longer than max_allowed_packet comes back NULL with only a
    // warning, so the table was extracted as empty: a MergeDelete delivery of that file deletes every row. The table is
    // built past the server's own packet size; on a server whose packet is too large to pass cheaply it is skipped.
    [Test]
    public void Extraction_OfATableLargerThanMaxAllowedPacket_IsComplete()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT @@GLOBAL.max_allowed_packet";
        var packet = Convert.ToInt64(command.ExecuteScalar());
        if (packet > 16 * 1048576) Assert.Ignore($"max_allowed_packet is {packet}; passing it would take a table this test should not build.");
        var rows = (int)(packet / 50000) + 20;
        var table = $"_e2e_pkt_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{table}` (id INT PRIMARY KEY, v LONGTEXT NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"INSERT INTO `{_testDb}`.`{table}` (id, v) VALUES (@id, REPEAT('x', 50000))";
            var id = command.CreateParameter();
            id.ParameterName = "@id";
            command.Parameters.Add(id);
            for (var i = 1; i <= rows; i++)
            {
                id.Value = i;
                command.ExecuteNonQuery();
            }
            command.Parameters.Clear();

            var json = _dataTongs.GetTableDataJson(command, null, _testDb, table, "`id`", null);

            Assert.That(json.Length, Is.GreaterThan(packet), "the extract must pass max_allowed_packet for this to test anything");
            Assert.That(JsonText.ParseArray(json).Count, Is.EqualTo(rows), "every row is extracted");
        }
        finally
        {
            command.Parameters.Clear();
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{table}`";
            command.ExecuteNonQuery();
        }
    }

    // Fractional seconds were formatted away ('%s' with no '%f'): DATETIME(6) 10:11:12.123456 extracted as 10:11:12.
    // A whole-second column must still extract without a fraction, so existing files do not change.
    [Test]
    public void EndToEnd_RoundTrip_FractionalSeconds()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_frac_s_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_frac_t_{Guid.NewGuid():N}".Substring(0, 30);
        const string columns = "id INT PRIMARY KEY, dt6 DATETIME(6) NULL, ts3 TIMESTAMP(3) NULL, t6 TIME(6) NULL, dt0 DATETIME NULL";
        try
        {
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{sourceTable}` ({columns})";
            command.ExecuteNonQuery();
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{targetTable}` ({columns})";
            command.ExecuteNonQuery();
            command.CommandText = $"INSERT INTO `{_testDb}`.`{sourceTable}` VALUES "
                                  + "(1, '2024-03-05 10:11:12.123456', '2024-03-05 10:11:12.456', '01:02:03.456789', '2024-03-05 10:11:12')";
            command.ExecuteNonQuery();

            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, sourceTable);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, sourceTable, "`id`", null);
            Assert.That(json, Does.Contain("\"2024-03-05T10:11:12\"").And.Contain("10:11:12.123456"),
                "a whole-second column keeps its old form; a fractional one carries its fraction: " + json);
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, "`id`",
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            command.CommandText = $@"SELECT CONCAT_WS(',', IF(d.dt6 <=> s.dt6, NULL, 'dt6'), IF(d.ts3 <=> s.ts3, NULL, 'ts3'),
                   IF(d.t6 <=> s.t6, NULL, 't6'), IF(d.dt0 <=> s.dt0, NULL, 'dt0'))
                FROM `{_testDb}`.`{sourceTable}` s LEFT JOIN `{_testDb}`.`{targetTable}` d ON d.id = s.id";
            Assert.That(Convert.ToString(command.ExecuteScalar()), Is.Empty, "the list names the columns that did not arrive equal");
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{sourceTable}`";
            command.ExecuteNonQuery();
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{targetTable}`";
            command.ExecuteNonQuery();
        }
    }

    // An object, array, number or boolean in a JSON column arrived through the delivery XML as a JSON string of its text.
    [Test]
    public void EndToEnd_RoundTrip_JsonValues_ThroughXml()
    {
        if (!TargetHasNativeJsonTable) Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_json_s_{Guid.NewGuid():N}"[..30];
        var targetTable = $"_e2e_json_t_{Guid.NewGuid():N}"[..30];
        void Exec(string sql)
        {
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        try
        {
            foreach (var table in new[] { sourceTable, targetTable })
                Exec($"CREATE TABLE `{_testDb}`.`{table}` (id INT PRIMARY KEY, doc JSON NULL, note TEXT NULL)");
            Exec($$"""
                INSERT INTO `{{_testDb}}`.`{{sourceTable}}` (id, doc, note) VALUES (1, '"null"', '1'), (2, '"hello"', 'true'), (3, '"1"', '{"a": 1}'), (4, '"{}"', NULL), (5, 'true', NULL),
                    (6, '1.5', NULL), (7, '{"a":null,"b":"x y"}', NULL), (8, '[1,"b"]', NULL), (9, NULL, NULL)
                """);

            var json = _dataTongs.GetTableDataJson(command, _dataTongs.GetSelectColumns(command, _testDb, sourceTable), _testDb, sourceTable, "`id`", null);
            var xml = _dataTongs.ToDeliveryXml(command, json, _testDb, sourceTable);
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, xml, "`id`", mergeUpdate: true, mergeDelete: false, disableTriggers: false,
                tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum, contentEncoding: "Xml");
            foreach (var batch in script.Split([";\r\n", ";\n"], StringSplitOptions.RemoveEmptyEntries))
                if (!string.IsNullOrWhiteSpace(batch))
                    Exec(batch);

            // MariaDB keeps a JSON column as the text it was given, and JSON_EXTRACT, read where JSON_TABLE cannot be used, writes a
            // space after each colon and comma.
            var spaced = Platform == Platform.MariaDb && !script.Contains("JSON_TABLE(");
            string Text(string row) => spaced ? $"JSON_COMPACT({row}.doc)" : $"CAST({row}.doc AS CHAR)";
            command.CommandText = $@"SELECT COALESCE(GROUP_CONCAT(CONCAT(s.id, ': ', COALESCE(CAST(d.doc AS CHAR), '<NULL>'), ' ', COALESCE(d.note, '')) ORDER BY s.id SEPARATOR ', '), '')
                FROM `{_testDb}`.`{sourceTable}` s LEFT JOIN `{_testDb}`.`{targetTable}` d ON d.id = s.id
                WHERE d.id IS NULL OR NOT (JSON_TYPE(s.doc) <=> JSON_TYPE(d.doc)) OR NOT ({Text("s")} <=> {Text("d")}) OR NOT (s.note <=> d.note)";
            Assert.That(Convert.ToString(command.ExecuteScalar()), Is.Empty, "the list names each row that did not arrive equal; the file: " + xml);
        }
        finally
        {
            foreach (var table in new[] { sourceTable, targetTable }) Exec($"DROP TABLE IF EXISTS `{_testDb}`.`{table}`");
        }
    }

    // Runs below MariaDB 10.6 too. MariaDB 10.4 has the check that marks a column as JSON, but its JSON_OBJECT wrote such a column as a
    // string of its text, so every value was delivered as that string. From 10.5 the same held for a text column with a check of its
    // own. And comparing two JSON_EXTRACT results in the merge ended the 10.4 server itself.
    [TestCase("Json")]
    [TestCase("Xml")]
    public void AnExtractedJsonColumn_DeliveredBack_KeepsEveryValue_AndUpdatesNoRowThatHasIt(string encoding)
    {
        if (Platform == Platform.MySQL && _serverVersionNum < 800) Assert.Ignore("Data delivery requires JSON_TABLE on MySQL (8.0).");
        using var command = _connection.CreateCommand();
        var name = $"_e2e_jrt_{Guid.NewGuid():N}"[..28];
        string source = $"`{_testDb}`.`{name}_s`", target = $"`{_testDb}`.`{name}_t`", writes = $"`{_testDb}`.`{name}_w`";
        void Exec(string sql)
        {
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        try
        {
            foreach (var table in new[] { source, target })
                Exec($"CREATE TABLE {table} (id INT PRIMARY KEY, doc JSON NULL, own LONGTEXT NULL, plain LONGTEXT NULL, CONSTRAINT `{name}_{(table == source ? "cs" : "ct")}` CHECK (json_valid(`own`)))");
            string[] documents = ["{\"a\":1,\"b\":[1.50,null]}", "\"text\"", "\"1\"", "\"null\"", "\"{}\"", "1", "true", "[]"];
            foreach (var table in new[] { source, target })
                Exec($"INSERT INTO {table} VALUES " + string.Join(", ", documents.Select((d, i) => $"({i}, '{d}', '{d}', '{d}')")) + ", (99, NULL, NULL, NULL)");
            Exec($"CREATE TABLE {writes} (id INT NOT NULL)");
            Exec($"CREATE TRIGGER `{_testDb}`.`{name}_u` AFTER UPDATE ON {target} FOR EACH ROW INSERT INTO {writes} VALUES (NEW.id)");

            var content = _dataTongs.GetTableDataJson(command, _dataTongs.GetSelectColumns(command, _testDb, name + "_s"), _testDb, name + "_s", "`id`", null);
            if (encoding == "Xml") content = _dataTongs.ToDeliveryXml(command, content, _testDb, name + "_s");
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, name + "_t", content, "`id`", mergeUpdate: true, mergeDelete: false, disableTriggers: false,
                tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum, contentEncoding: encoding);
            // SchemaQuench installs the helper in every database it deploys to.
            if (script.Contains("SchemaSmith_JsonScalarStr")) ForgeKindler.KindleTheForge(command, Platform);
            void Deliver()
            {
                foreach (var batch in script.Split([";\r\n", ";\n"], StringSplitOptions.RemoveEmptyEntries))
                    if (!string.IsNullOrWhiteSpace(batch))
                        Exec(batch);
            }
            // A MariaDB JSON column keeps its text, which the row source may space differently.
            string Text(string row, string column) => Platform == Platform.MariaDb && column != "plain" ? $"JSON_COMPACT({row}.{column})" : $"CAST({row}.{column} AS CHAR)";
            string Changed()
            {
                command.CommandText = "SELECT COALESCE(GROUP_CONCAT(CONCAT_WS(' ', s.id, s.plain, 'is now', d.doc, d.own, d.plain) ORDER BY s.id SEPARATOR ' | '), '') " +
                    $"FROM {source} s LEFT JOIN {target} d ON d.id = s.id WHERE d.id IS NULL OR " +
                    string.Join(" OR ", new[] { "doc", "own", "plain" }.Select(c => $"NOT ({Text("s", c)} <=> {Text("d", c)})"));
                return Convert.ToString(command.ExecuteScalar());
            }

            Deliver();
            command.CommandText = $"SELECT COUNT(*) FROM {writes}";
            var updated = Convert.ToInt32(command.ExecuteScalar());
            var overTheSameRows = Changed();
            Exec($"DELETE FROM {target}");
            Deliver();
            Assert.Multiple(() =>
            {
                Assert.That(overTheSameRows, Is.Empty, "rows that already held the values; the file: " + content);
                Assert.That(updated, Is.EqualTo(0), "rows written although they held the delivered values");
                Assert.That(Changed(), Is.Empty, "rows delivered into the empty table; the file: " + content);
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS {source}, {target}, {writes}");
        }
    }

    // A content file 2026.12.0 extracted from MariaDB 10.4 holds each JSON value as a string of its text. Delivered over the rows it came
    // from, it changes none of them; a value that did change is written.
    [Test]
    public void AFileHoldingJsonValuesAsStringsOfTheirText_LeavesTheRowsThatHoldThem()
    {
        if (Platform != Platform.MariaDb) Assert.Ignore("Only MariaDB wrote such a file.");
        using var command = _connection.CreateCommand();
        var table = $"_e2e_jold_{Guid.NewGuid():N}"[..28];
        string Rows()
        {
            command.CommandText = $"SELECT GROUP_CONCAT(CONCAT(id, ' ', own) ORDER BY id SEPARATOR ' | ') FROM `{_testDb}`.`{table}`";
            return Convert.ToString(command.ExecuteScalar());
        }
        try
        {
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{table}` (id INT PRIMARY KEY, own LONGTEXT CHARACTER SET utf8mb4 NULL, n INT, CHECK (json_valid(`own`)))";
            command.ExecuteNonQuery();
            string[] stored = ["{\"a\": 1,\"p\":\"x/y\"}", "\"text\"", "1", "true", "[1, 2]", "\"caf\u00e9 \U0001f600\"", "2"];
            command.CommandText = $"INSERT INTO `{_testDb}`.`{table}` VALUES " + string.Join(", ", stored.Select((d, i) => $"({i}, '{d}', 1)"));
            command.ExecuteNonQuery();
            var before = Rows();
            var file = "[" + string.Join(",", stored.Select((d, i) => $"{{\"id\":{i},\"own\":{Newtonsoft.Json.JsonConvert.SerializeObject(i == 6 ? "3" : d)},\"n\":2}}")) + "]";

            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, table, file, "`id`", mergeUpdate: true, mergeDelete: false, disableTriggers: false,
                tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
            if (script.Contains("SchemaSmith_JsonScalarStr")) ForgeKindler.KindleTheForge(command, Platform);
            foreach (var batch in script.Split([";\r\n", ";\n"], StringSplitOptions.RemoveEmptyEntries).Where(b => !string.IsNullOrWhiteSpace(b)))
            {
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            Assert.That(Rows(), Is.EqualTo(before.Replace("6 2", "6 \"3\"")), "every row was written, for its column n");
            command.CommandText = $"SELECT COUNT(*) FROM `{_testDb}`.`{table}` WHERE n = 2";
            Assert.That(Convert.ToInt32(command.ExecuteScalar()), Is.EqualTo(stored.Length), "setup: the update reached every row");
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{table}`";
            command.ExecuteNonQuery();
        }
    }

    // The JSON parser of MySQL 8.0 and 8.4 reads some numbers of 16 or 17 digits one bit off: 1.4809999999999999 is one, and several of the
    // sums below are others.
    private static readonly double[] Doubles =
        [0.1 + 0.2, 1.0000000000000002, 123456789.12345678, 2.2250738585072014e-308, double.MaxValue, -double.MaxValue, 0.1, 1d / 3, Math.PI, 0,
            1.4809999999999999, .. Enumerable.Range(0, 899).Select(i => 1 + i * 37 / 10000d)];

    private static readonly float[] Singles =
        [123456.7890625f, 16777215f, 1.0000001f, 3.1415927f, 0.1f, float.MaxValue, -float.MaxValue, 1.17549435e-38f, 0f, -1.5f,
            .. Enumerable.Range(0, 900).Select(i => 1000 + i / 100f)];

    private void CreateFloats(IDbCommand command, string table)
    {
        command.CommandText = $"CREATE TABLE `{_testDb}`.`{table}` (id INT PRIMARY KEY, f FLOAT NULL, d DOUBLE NULL)";
        command.ExecuteNonQuery();
        command.CommandText = $"INSERT INTO `{_testDb}`.`{table}` VALUES " + string.Join(", ", Singles.Select((f, i) =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"({i}, {(double)f:E16}, {Doubles[i]:E16})"))) + $", ({Singles.Length}, NULL, NULL)";
        command.ExecuteNonQuery();
    }

    // MariaDB's JSON_OBJECT writes a FLOAT with six significant digits, so 16777215 was extracted as 16777200. MySQL's are
    // strings, as its decimals are: a tokenized script hands it the file as it is.
    [Test]
    public void TableDataJson_FloatAndDouble_AreWrittenExactly()
    {
        using var command = _connection.CreateCommand();
        var table = $"_e2e_flt_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            CreateFloats(command, table);

            var json = _dataTongs.GetTableDataJsonMySql(command, _testDb, table, "`id`", null, null);

            var rows = JArray.Parse(json);
            Assert.Multiple(() =>
            {
                Assert.That(rows.Take(Singles.Length).Select(r => (float)(double)r["f"]), Is.EqualTo(Singles), json);
                Assert.That(rows.Take(Doubles.Length).Select(r => (double)r["d"]), Is.EqualTo(Doubles), json);
                Assert.That(rows.Last!["f"]!.Type, Is.EqualTo(JTokenType.Null));
                Assert.That(rows.Last!["d"]!.Type, Is.EqualTo(JTokenType.Null));
                var type = Platform == Platform.MariaDb ? JTokenType.Integer : JTokenType.String;
                Assert.That(rows[1]["f"]!.Type, Is.EqualTo(type), "16777215");
            });
        }
        finally
        {
            DropTables(command, table);
        }
    }

    // A file from an earlier version, or written by hand, carries them as numbers.
    [TestCase(false)]
    [TestCase(true)]
    public void EndToEnd_RoundTrip_FloatAndDouble(bool asNumbers)
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_flts_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_fltt_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            CreateFloats(command, sourceTable);
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{targetTable}` (id INT PRIMARY KEY, f FLOAT NULL, d DOUBLE NULL)";
            command.ExecuteNonQuery();

            var json = _dataTongs.GetTableDataJsonMySql(command, _testDb, sourceTable, "`id`", null, null);
            if (asNumbers) json = FloatsAsNumbers(json);
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, "`id`",
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries).Where(b => !string.IsNullOrWhiteSpace(b)))
            {
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            // Compared as doubles: the engine's own text of a FLOAT has six digits.
            command.CommandText = $@"SELECT COUNT(*) FROM `{_testDb}`.`{sourceTable}` s JOIN `{_testDb}`.`{targetTable}` t ON t.id = s.id
                WHERE t.f + 0e0 <=> s.f + 0e0 AND t.d <=> s.d";
            Assert.That(Convert.ToInt32(command.ExecuteScalar()), Is.EqualTo(Singles.Length + 1), json);
        }
        finally
        {
            DropTables(command, sourceTable, targetTable);
        }
    }

    // The substituted script is the file as it stands, so only the strings DataTongs writes can arrive exactly on MySQL.
    [Test]
    public void TokenizedScript_DeliversFloatAndDoubleExactly()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_fltk_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_fltu_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            CreateFloats(command, sourceTable);
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{targetTable}` (id INT PRIMARY KEY, f FLOAT NULL, d DOUBLE NULL)";
            command.ExecuteNonQuery();
            var json = _dataTongs.GetTableDataJsonMySql(command, _testDb, sourceTable, "`id`", null, null);
            var token = $"{targetTable}.tabledata";
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, "`id`",
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: true, mergeFilter: null, contentFileToken: token, mySqlServerVersionNum: DeliveryVersionNum);

            int Delivered(string content)
            {
                command.CommandText = $"DELETE FROM `{_testDb}`.`{targetTable}`";
                command.ExecuteNonQuery();
                var resolved = Schema.Domain.SqlScript.TokenReplace(script, new List<KeyValuePair<string, string>> { new(token, content) }, Platform);
                foreach (var batch in resolved.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries).Where(b => !string.IsNullOrWhiteSpace(b)))
                {
                    command.CommandText = batch;
                    command.ExecuteNonQuery();
                }
                command.CommandText = $@"SELECT COUNT(*) FROM `{_testDb}`.`{sourceTable}` s JOIN `{_testDb}`.`{targetTable}` t ON t.id = s.id
                    WHERE t.f + 0e0 <=> s.f + 0e0 AND t.d <=> s.d";
                return Convert.ToInt32(command.ExecuteScalar());
            }

            Assert.That(Delivered(json), Is.EqualTo(Singles.Length + 1));
            // An earlier version's file, with numbers: extracted again, it arrives exactly. MySQL 9 reads the numbers right too.
            if (Platform == Platform.MySQL && _serverVersionNum < 900)
                AssertEarlierFileMeetsTheStatedLimit(command, sourceTable, targetTable, () => Delivered(FloatsAsNumbers(json)));
        }
        finally
        {
            DropTables(command, sourceTable, targetTable);
        }
    }

    // MySQL before 9 reads a file whose FLOAT and DOUBLE values are JSON numbers in one of two ways, by version:
    //  - 8.0.11 to 8.0.20, where delivery reads each value as JSON text, refuse the largest FLOATs, whose text has one digit
    //    too few (error 1264, SQLSTATE 22003), and deliver no row;
    //  - 8.0.21 and later deliver every row, with the largest FLOATs as NULL and some DOUBLEs one step off in the last digit.
    // Anything else fails: a row lost without an error, a wrong FLOAT, a DOUBLE further off, or a NULL elsewhere.
    private void AssertEarlierFileMeetsTheStatedLimit(IDbCommand command, string sourceTable, string targetTable, Func<int> deliver)
    {
        DbException refused = null;
        try { deliver(); }
        catch (DbException ex) { refused = ex; }

        command.CommandText = $@"SELECT s.id, s.f + 0e0, t.f + 0e0, s.d, t.d, t.id IS NULL FROM `{_testDb}`.`{sourceTable}` s
            LEFT JOIN `{_testDb}`.`{targetTable}` t ON t.id = s.id ORDER BY s.id";
        var rows = new List<(int Id, double? SourceF, double? TargetF, double? SourceD, double? TargetD, bool Missing)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                rows.Add((reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetDouble(1), reader.IsDBNull(2) ? null : reader.GetDouble(2),
                    reader.IsDBNull(3) ? null : reader.GetDouble(3), reader.IsDBNull(4) ? null : reader.GetDouble(4), Convert.ToInt32(reader.GetValue(5)) == 1));

        if (refused != null)
        {
            Assert.Multiple(() =>
            {
                Assert.That(refused.SqlState, Is.EqualTo("22003"), refused.Message);
                Assert.That(refused.Message, Does.Contain("Out of range value for column 'f'"));
                Assert.That(rows.Count(r => !r.Missing), Is.Zero, "a refused file delivers no row");
            });
            return;
        }

        var largest = new[] { Array.IndexOf(Singles, float.MaxValue), Array.IndexOf(Singles, -float.MaxValue) };
        // Compared by their bits: exactly equal, or adjacent doubles (one step off).
        static long? Bits(double? value) => value.HasValue ? BitConverter.DoubleToInt64Bits(value.Value) : null;
        static bool WithinOneStep(double? source, double? target) =>
            Bits(source) == Bits(target) || (source.HasValue && target.HasValue && Math.Abs(Bits(source)!.Value - Bits(target)!.Value) == 1);
        Assert.Multiple(() =>
        {
            Assert.That(rows.Where(r => r.Missing).Select(r => r.Id), Is.Empty, "a row lost without an error");
            Assert.That(rows.Where(r => largest.Contains(r.Id)).Select(r => r.TargetF), Is.All.Null, "the largest FLOATs arrive as NULL");
            Assert.That(rows.Where(r => !largest.Contains(r.Id) && Bits(r.TargetF) != Bits(r.SourceF)).Select(r => r.Id), Is.Empty, "a FLOAT arrived changed");
            Assert.That(rows.Where(r => !WithinOneStep(r.SourceD, r.TargetD)).Select(r => r.Id), Is.Empty, "a DOUBLE more than one step off");
        });
    }

    private static string FloatsAsNumbers(string json) =>
        System.Text.RegularExpressions.Regex.Replace(json, "(\"[fd]\": ?)\"([^\"]+)\"", "$1$2");

    private const string NegativeTimeColumns = "id INT PRIMARY KEY, t1 TIME(1) NULL, t3 TIME(3) NULL, t6 TIME(6) NULL, t0 TIME NULL";

    private static readonly string[][] NegativeTimes =
    [
        ["-00:00:01.5", "-00:00:01.500", "-00:00:01.500000", "-00:00:01"],
        ["-10:00:00.2", "-10:00:00.250", "-10:00:00.250001", "-10:00:00"],
        ["-00:00:00.1", "-00:00:00.001", "-00:00:00.000001", "00:00:00"],
        ["-838:59:58.9", "-838:59:58.999", "-838:59:58.999999", "-838:59:59"],
        ["01:02:03.4", "01:02:03.456", "01:02:03.456789", "01:02:03"]
    ];

    private void CreateNegativeTimes(IDbCommand command, string table)
    {
        command.CommandText = $"CREATE TABLE `{_testDb}`.`{table}` ({NegativeTimeColumns})";
        command.ExecuteNonQuery();
        command.CommandText = $"INSERT INTO `{_testDb}`.`{table}` VALUES "
                              + string.Join(", ", NegativeTimes.Select((row, i) => $"({i + 1}, '{string.Join("', '", row)}')"));
        command.ExecuteNonQuery();
    }

    private void DropTables(IDbCommand command, params string[] tables)
    {
        foreach (var table in tables)
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{table}`";
            command.ExecuteNonQuery();
        }
    }

    // A negative TIME's '%f' begins with a minus sign of its own, so -00:00:01.500 was extracted as -00:00:01.-50.
    [Test]
    public void TableDataJson_NegativeTimeWithAFraction_IsWrittenAsStored()
    {
        using var command = _connection.CreateCommand();
        var table = $"_e2e_neg_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            CreateNegativeTimes(command, table);

            var json = _dataTongs.GetTableDataJsonMySql(command, _testDb, table, "`id`", null, null);

            var rows = JArray.Parse(json).Select(row => new[] { (string)row["t1"], (string)row["t3"], (string)row["t6"], (string)row["t0"] }).ToArray();
            Assert.That(rows, Is.EqualTo(NegativeTimes), json);
        }
        finally
        {
            DropTables(command, table);
        }
    }

    [Test]
    public void EndToEnd_RoundTrip_NegativeTimeWithAFraction()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_negs_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_negt_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            CreateNegativeTimes(command, sourceTable);
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{targetTable}` ({NegativeTimeColumns})";
            command.ExecuteNonQuery();

            var json = _dataTongs.GetTableDataJsonMySql(command, _testDb, sourceTable, "`id`", null, null);
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, "`id`",
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries).Where(b => !string.IsNullOrWhiteSpace(b)))
            {
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            command.CommandText = $"SELECT GROUP_CONCAT(CONCAT_WS(' ', t1, t3, t6, t0) ORDER BY id SEPARATOR ', ') FROM `{_testDb}`.`{targetTable}`";
            Assert.That(Convert.ToString(command.ExecuteScalar()), Is.EqualTo(string.Join(", ", NegativeTimes.Select(row => string.Join(" ", row)))), json);
        }
        finally
        {
            DropTables(command, sourceTable, targetTable);
        }
    }

    // The rows are written in key order so the file is stable across extractions. JSON_ARRAYAGG takes no ORDER BY on
    // MySQL, and an ORDER BY on the one-row aggregate orders nothing, so the rows came out in scan order: the primary
    // key's, not the key the data is matched on.
    [Test]
    public void TableDataJson_RowsFollowTheOrderColumns_NotTheScanOrder()
    {
        using var command = _connection.CreateCommand();
        var table = $"_e2e_ord_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{table}` (id INT PRIMARY KEY, code VARCHAR(10) NOT NULL UNIQUE, note VARCHAR(10) NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"INSERT INTO `{_testDb}`.`{table}` VALUES (1, 'c', 'x'), (2, 'a', 'y'), (3, 'b', 'z')";
            command.ExecuteNonQuery();

            var json = _dataTongs.GetTableDataJsonMySql(command, _testDb, table, "`code`", null, null);

            var codes = JArray.Parse(json).Select(row => (string)row["code"]).ToArray();
            Assert.That(codes, Is.EqualTo(new[] { "a", "b", "c" }), json);
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{table}`";
            command.ExecuteNonQuery();
        }
    }

    // The file is written as the server prints it, so ordering the rows must not change how they print: in key order
    // the output is exactly what the engine's own JSON_ARRAYAGG prints, and an existing data file does not churn.
    [Test]
    public void TableDataJson_InKeyOrder_PrintsAsJsonArrayAggDoes()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT VERSION()";
        var version = Convert.ToString(command.ExecuteScalar()) ?? "";
        var parts = version.Split('.', '-');
        if (Platform == Platform.MariaDb && int.Parse(parts[0]) * 100 + int.Parse(parts[1]) < 1005)
            Assert.Ignore("MariaDB has JSON_ARRAYAGG from 10.5.");
        if (Platform == Platform.MySQL && int.Parse(parts[0]) * 10000 + int.Parse(parts[1]) * 100 + int.Parse(parts[2]) < 50722)
            Assert.Ignore("MySQL has JSON_ARRAYAGG from 5.7.22; the test reads its output as the expected form.");
        var table = $"_e2e_fmt_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{table}` (id INT PRIMARY KEY, s VARCHAR(50) NULL, d DECIMAL(10,3) NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"INSERT INTO `{_testDb}`.`{table}` VALUES (1, 'he said \\\"hi\\\"', 1.500), (2, NULL, NULL), (3, 'ünïcødé', -0.001)";
            command.ExecuteNonQuery();

            var json = _dataTongs.GetTableDataJsonMySql(command, _testDb, table, "`id`", null, null);

            var decimalValue = Platform == Platform.MariaDb ? "d" : "CAST(d AS CHAR)";
            command.CommandText = $"SELECT CAST(JSON_ARRAYAGG(JSON_OBJECT('id', id, 's', s, 'd', {decimalValue})) AS CHAR) FROM `{_testDb}`.`{table}`";
            Assert.That(json, Is.EqualTo(Convert.ToString(command.ExecuteScalar())));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{table}`";
            command.ExecuteNonQuery();
        }
    }

    // A configured SelectColumns used to stand each selected column in as plain varchar, so a selected binary column
    // was written raw instead of base64 and a DATETIME(6) lost its fraction. It now narrows the real column list.
    [Test]
    public void EndToEnd_SelectColumns_KeepTheirTypes()
    {
        if (!TargetHasNativeJsonTable)
            Assert.Ignore("Data delivery requires native JSON_TABLE (MySQL 8.0 / MariaDB 10.6).");
        using var command = _connection.CreateCommand();
        var sourceTable = $"_e2e_sel_s_{Guid.NewGuid():N}".Substring(0, 30);
        var targetTable = $"_e2e_sel_t_{Guid.NewGuid():N}".Substring(0, 30);
        try
        {
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{sourceTable}` (id INT PRIMARY KEY, bl VARBINARY(16) NULL, dt6 DATETIME(6) NULL, other INT NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"CREATE TABLE `{_testDb}`.`{targetTable}` (id INT PRIMARY KEY, bl VARBINARY(16) NULL, dt6 DATETIME(6) NULL, other INT NULL)";
            command.ExecuteNonQuery();
            command.CommandText = $"INSERT INTO `{_testDb}`.`{sourceTable}` VALUES (1, 0xDEADBEEF00, '2024-03-05 10:11:12.123456', 42)";
            command.ExecuteNonQuery();

            var json = _dataTongs.GetTableDataJsonMySql(command, _testDb, sourceTable, "`id`", null, "`id`, `bl`, `dt6`");
            Assert.That(json, Does.Not.Contain("other"), "a column that was not selected must not be extracted: " + json);
            var script = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, targetTable, json, "`id`",
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
            foreach (var batch in script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                command.CommandText = batch;
                command.ExecuteNonQuery();
            }

            command.CommandText = $@"SELECT CONCAT_WS(',', IF(d.bl <=> s.bl, NULL, 'bl'), IF(d.dt6 <=> s.dt6, NULL, 'dt6'))
                FROM `{_testDb}`.`{sourceTable}` s LEFT JOIN `{_testDb}`.`{targetTable}` d ON d.id = s.id";
            Assert.That(Convert.ToString(command.ExecuteScalar()), Is.Empty, "the list names the selected columns that did not arrive equal");
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{sourceTable}`";
            command.ExecuteNonQuery();
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{targetTable}`";
            command.ExecuteNonQuery();
        }
    }

    [Test]
    public void EndToEnd_RoundTrip_HandlesBinaryData()
    {
        using var command = _connection.CreateCommand();
        var tableName = $"_e2e_binary_{Guid.NewGuid():N}".Substring(0, 30);

        try
        {
            // Create table with binary column
            command.CommandText = $@"
                CREATE TABLE `{_testDb}`.`{tableName}` (
                    id INT PRIMARY KEY,
                    data VARBINARY(100)
                )";
            command.ExecuteNonQuery();

            // Insert binary data
            var binaryData = new byte[] { 0x48, 0x65, 0x6C, 0x6C, 0x6F }; // "Hello" in ASCII
            command.CommandText = $"INSERT INTO `{_testDb}`.`{tableName}` VALUES (1, @data)";
            command.Parameters.Clear();
            var param = command.CreateParameter();
            param.ParameterName = "@data";
            param.Value = binaryData;
            command.Parameters.Add(param);
            command.ExecuteNonQuery();
            command.Parameters.Clear();

            // Extract - binary should be Base64 encoded
            var selectColumns = _dataTongs.GetSelectColumns(command, _testDb, tableName);
            var json = _dataTongs.GetTableDataJson(command, selectColumns, _testDb, tableName, "`id`", null);

            // Verify Base64 encoding
            var expectedBase64 = Convert.ToBase64String(binaryData);
            Assert.That(json, Does.Contain(expectedBase64));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{tableName}`";
            command.ExecuteNonQuery();
        }
    }

    [Test]
    public void EndToEnd_MultipleTablesWorkflow()
    {
        if (Platform == Platform.MySQL && _serverVersionNum < 800)
            Assert.Ignore("Data delivery requires JSON_TABLE on MySQL (8.0+); the refusal below it is asserted by EndToEnd_ContentFileCanBeConsumedBySchemaQuench.");
        // Simulate extracting multiple related tables
        using var command = _connection.CreateCommand();

        // Extract country (parent)
        var countrySelectColumns = _dataTongs.GetSelectColumns(command, _testDb, "country");
        var countryKeys = MergeScriptHelper.GetKeyColumns(Platform, command, _testDb, "country");
        var countryJson = _dataTongs.GetTableDataJson(command, countrySelectColumns, _testDb, "country", countryKeys, "country_id <= 5");

        // Extract city (child with FK to country)
        var citySelectColumns = _dataTongs.GetSelectColumns(command, _testDb, "city");
        var cityKeys = MergeScriptHelper.GetKeyColumns(Platform, command, _testDb, "city");
        var cityJson = _dataTongs.GetTableDataJson(command, citySelectColumns, _testDb, "city", cityKeys, "country_id <= 5");

        // Write content files
        File.WriteAllText(Path.Combine(_testOutputDir, "country.tabledata"), FormatJson(countryJson));
        File.WriteAllText(Path.Combine(_testOutputDir, "city.tabledata"), FormatJson(cityJson));

        // Generate scripts (Upsert: mergeUpdate=true, mergeDelete=false)
        var countryScript = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, "country", countryJson, countryKeys,
            mergeUpdate: true, mergeDelete: false, disableTriggers: false,
            tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);
        var cityScript = MergeScriptHelper.BuildMergeScript(Platform, command, _testDb, "city", cityJson, cityKeys,
            mergeUpdate: true, mergeDelete: false, disableTriggers: false,
            tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: DeliveryVersionNum);

        File.WriteAllText(Path.Combine(_testOutputDir, "Populate country.sql"), countryScript);
        File.WriteAllText(Path.Combine(_testOutputDir, "Populate city.sql"), cityScript);

        // Verify files exist
        Assert.That(File.Exists(Path.Combine(_testOutputDir, "country.tabledata")), Is.True);
        Assert.That(File.Exists(Path.Combine(_testOutputDir, "city.tabledata")), Is.True);
        Assert.That(File.Exists(Path.Combine(_testOutputDir, "Populate country.sql")), Is.True);
        Assert.That(File.Exists(Path.Combine(_testOutputDir, "Populate city.sql")), Is.True);

        // City script should have FK checks disabled
        Assert.That(cityScript, Does.Not.Contain("FOREIGN_KEY_CHECKS"));
    }

    #region Helper Methods

    private static string FormatJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]" || json == "null")
            return "[]";

        return json
            .Replace("},{", "},\n{")
            .Replace("[{", "[\n{")
            .Replace("}]", "}\n]");
    }

    #endregion
}
