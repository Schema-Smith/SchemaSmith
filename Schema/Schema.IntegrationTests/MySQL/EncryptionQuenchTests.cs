// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using MySqlConnector;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Domain.MySQL;

namespace Schema.IntegrationTests.MySQL;

/// <summary>
/// At-rest table encryption on MySQL: <c>Encryption: "Y"</c> becomes <c>ENCRYPTION='Y'</c>, applied on CREATE
/// (<c>SchemaSmith_MissingTableAndColumnQuench</c>), converged on an existing table in both directions
/// (<c>SchemaSmith_ModifiedTableQuench</c>), read back by extraction, and left alone by a redeploy. The MariaDB
/// twin is <c>Schema.IntegrationTests.MariaDb.EncryptionQuenchTests</c>.
/// <para><b>Why this is [Explicit].</b> ENCRYPTION='Y' needs a keyring, which no container CI or the demo setup
/// starts. A MySQL 8.0 server started with <c>--early-plugin-load=keyring_file.so
/// --keyring_file_data=/var/lib/mysql-keyring/keyring</c> has one (from Git Bash, set MSYS_NO_PATHCONV=1, or the
/// path reaches Docker rewritten to a Windows one and the keyring silently fails to load). Point the MySQL
/// settings at such a server and run this fixture by name.</para>
/// </summary>
[Explicit("MySQL at-rest encryption needs a keyring, which no CI or demo container has. "
           + "Run by name against MySQL 8.0 started with --early-plugin-load=keyring_file.so and --keyring_file_data.")]
[TestFixture]
public class EncryptionQuenchTests
{
    private const string TableName = "mysql_encryption_quench_test";

    private IDbConnection _connection = null!;
    private string _testDb = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _testDb = FixtureSetup.MainDb;
        _connection = DbConnectionFactory.ForPlatform(Platform.MySQL).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        _connection.Open();

        // Probe rather than assume: an explicit run against a server without a keyring should say why, not look broken.
        Exec($"DROP TABLE IF EXISTS `{_testDb}`.`{TableName}`");
        try
        {
            Exec($"CREATE TABLE `{_testDb}`.`{TableName}` (id INT PRIMARY KEY) ENGINE=InnoDB ENCRYPTION='Y'");
        }
        catch (MySqlException ex)
        {
            // Narrow on purpose: a keyring-less server rejects this DDL with a MySqlException, and that is the only
            // case worth turning into an Ignore. A broken connection or fixture must still fail.
            Assert.Ignore("MySQL encryption is unavailable on this target (no working keyring): " + ex.Message);
        }
        Exec($"DROP TABLE IF EXISTS `{_testDb}`.`{TableName}`");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _connection?.Close();
        _connection?.Dispose();
    }

    [SetUp]
    public void DropTestTable() => Exec($"DROP TABLE IF EXISTS `{_testDb}`.`{TableName}`");

    [TearDown]
    public void TearDown() => Exec($"DROP TABLE IF EXISTS `{_testDb}`.`{TableName}`");

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private string ScalarStr(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        var r = cmd.ExecuteScalar();
        return r == null || r == DBNull.Value ? null : r.ToString();
    }

    // The table's encryption as the server reports it: 'Y' or 'N'. Read through the same helper the deploy uses, since
    // CREATE_OPTIONS spells the value ENCRYPTION='Y' on MySQL 8.0 and an absent option means not encrypted.
    private string ServerEncryption() => ScalarStr(
        "SELECT UPPER(COALESCE(SchemaSmith_CreateOption(CREATE_OPTIONS, 'ENCRYPTION'), 'N')) FROM INFORMATION_SCHEMA.TABLES "
        + $"WHERE TABLE_SCHEMA = '{_testDb}' AND TABLE_NAME = '{TableName}'");

    private string CreateOptions() => ScalarStr(
        $"SELECT COALESCE(CREATE_OPTIONS, '') FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{_testDb}' AND TABLE_NAME = '{TableName}'") ?? "";

    private void Deploy(string extraProps, bool whatIf = false)
    {
        var json = "[{ \"Name\": \"`" + TableName + "`\", \"Engine\": \"InnoDB\"" + extraProps
                   + ", \"Columns\": [ { \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false } ],"
                   + " \"Indexes\": [ { \"Name\": \"`PRIMARY`\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" } ] }]";
        Exec($"CALL SchemaSmith_TableQuench('EncryptionQuenchProduct', '{_testDb}', '{json.Replace("'", "''")}', {(whatIf ? 1 : 0)}, 0, 0)");
    }

    // The table rows this session's audit holds, as "action|detail".
    private string TableAudit() => ScalarStr(
        $"SELECT GROUP_CONCAT(CONCAT(ActionType, '|', COALESCE(Detail, '')) ORDER BY ActionType SEPARATOR ';') FROM SchemaSmith_ChangeAudit "
        + $"WHERE SessionId = CONNECTION_ID() AND ObjectType = 'table' AND ObjectName = '{TableName}'");

    private string ExtractedJson()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', '{TableName}')";
        var r = cmd.ExecuteScalar();
        return r == null || r == DBNull.Value ? "" : r.ToString();
    }

    [Test]
    public void Encryption_IsAppliedOnCreate_AndRoundTrips()
    {
        Deploy(", \"Encryption\": \"Y\"");

        Assert.That(ServerEncryption(), Is.EqualTo("Y"), CreateOptions());
        var extracted = ExtractedJson();
        if (PlatformDeserializer.DeserializeTable(extracted, Platform.MySQL) is not MySqlTable table)
        {
            Assert.Fail("Extraction must deserialize to a MySqlTable.");
            return;
        }
        Assert.That(table.Encryption?.ToUpperInvariant(), Is.EqualTo("Y"), extracted);
    }

    [Test]
    public void ATableDeclaringNoEncryption_ExtractsWithoutIt()
    {
        Deploy("");

        var extracted = ExtractedJson();
        Assert.Multiple(() =>
        {
            Assert.That(ServerEncryption(), Is.EqualTo("N"), CreateOptions());
            Assert.That(PlatformDeserializer.DeserializeTable(extracted, Platform.MySQL) is MySqlTable { Encryption: null or "N" or "n" },
                Is.True, extracted);
        });
    }

    [Test]
    public void Converge_PlainTableRedeployedEncrypted_BecomesEncrypted()
    {
        Deploy("");
        Assert.That(ServerEncryption(), Is.EqualTo("N"), "precondition: the table deploys unencrypted first");
        Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");
        Deploy(", \"Encryption\": \"Y\"", whatIf: true);
        var preview = TableAudit();
        Assert.That(ServerEncryption(), Is.EqualTo("N"), "the preview leaves the table as it was");

        Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");
        Deploy(", \"Encryption\": \"Y\"");

        Assert.Multiple(() =>
        {
            Assert.That(ServerEncryption(), Is.EqualTo("Y"), "an existing table declared encrypted is altered to encrypted");
            Assert.That(preview, Does.StartWith("wouldModify|ENCRYPTION: N -> Y").And.Not.Contains(";"), "the preview lists the change once");
            Assert.That(TableAudit(), Does.StartWith("modified|ENCRYPTION: N -> Y").And.Not.Contains(";"), "the deploy records it once");
        });
    }

    [Test]
    public void Converge_EncryptedTableRedeployedWithN_BecomesUnencrypted()
    {
        Deploy(", \"Encryption\": \"Y\"");
        Assert.That(ServerEncryption(), Is.EqualTo("Y"), "precondition: the table deploys encrypted first");

        Deploy(", \"Encryption\": \"N\"");

        Assert.That(ServerEncryption(), Is.EqualTo("N"), "an encrypted table declared 'N' is altered back to unencrypted");
    }

    [Test]
    public void RedeployingEncrypted_LeavesTheTableAsItIs()
    {
        const string props = ", \"Encryption\": \"Y\"";
        Deploy(props);
        var first = CreateOptions();

        Assert.DoesNotThrow(() => Deploy(props), "a second identical deploy of an encrypted table must not fail");
        Assert.That(CreateOptions(), Is.EqualTo(first), "and must not change the table's options");
    }

    [Test]
    public void MariaDbsEncryptedProperty_IsNeverEmittedOnMySql()
    {
        // ENCRYPTED=YES is MariaDB's grammar and a syntax error on MySQL; a hand-written package may still name it.
        Assert.DoesNotThrow(() => Deploy(", \"Encrypted\": true"));

        Assert.That(ServerEncryption(), Is.EqualTo("N"), CreateOptions());
    }
}
