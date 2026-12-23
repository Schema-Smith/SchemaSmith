// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

namespace Schema.IntegrationTests.MariaDb;

/// <summary>
/// A temporal column still in MariaDB's pre-10.0 storage format reports <c>datetime(3) /* mariadb-5.3 */</c>. Extraction
/// copied the note into the package and the compare never matched it, so the column was rebuilt every deploy. The old
/// format is a global setting, so it is switched off only for the one CREATE, with no other test process on the server.
/// </summary>
[Category("MariaDb")]
[Category("Integration")]
[Category("ServerGlobal")]
[TestFixture]
[NonParallelizable]
public class OldTemporalFormatTests
{
    private readonly string _table = $"old53_{Guid.NewGuid():N}"[..20];
    private IDbConnection _connection = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        _connection.Open();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown() => _connection?.Dispose();

    [Test]
    public void AnOldFormatTemporalColumn_ExtractsAndRedeploysWithoutChange()
    {
        try
        {
            using (ServerGlobalGuard.Exclusive(Platform.MariaDb, FixtureSetup.GetMainDbConnectionString(), "mysql56_temporal_format"))
            {
                Exec("SET @ss_saved = @@GLOBAL.mysql56_temporal_format");
                Exec("SET GLOBAL mysql56_temporal_format = OFF");
                try { Exec($"CREATE TABLE `{_table}` (id INT NOT NULL PRIMARY KEY, d DATETIME(3) NULL)"); }
                finally { Exec("SET GLOBAL mysql56_temporal_format = @ss_saved"); }
            }

            var json = Scalar($"CALL SchemaSmith_GenerateTableJSON('{FixtureSetup.MainDb}', '{_table}')");
            Assert.That(json, Does.Contain(_table).And.Not.Contain("mariadb-5.3"));

            Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");
            Exec($"CALL SchemaSmith_TableQuench('OldFormatProduct', '{FixtureSetup.MainDb}', '{json.Replace("'", "''")}', 0, 0, 0)");
            Assert.That(Scalar($"SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectName LIKE '{_table}%'"), Is.EqualTo("0"),
                "the extract deployed back onto its own table must change nothing");
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS `{_table}`");
        }
    }

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private string Scalar(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString();
    }
}
