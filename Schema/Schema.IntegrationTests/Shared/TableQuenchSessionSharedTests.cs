// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using NUnit.Framework;
using Schema.Configuration;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// The MySQL-family combined SchemaSmith_TableQuench takes a deploy's settings from session variables, which an in-process
/// caller sets with MySqlQuenchSession. The wrapper used to reset the rebuild policy to NEVER, so a caller's policy could
/// never reach a table through it, and it left the destructive policy alone, so whatever a connection last carried
/// applied. It now applies what its caller set and nothing else; the caller sets every variable before each call.
/// </summary>
public abstract class TableQuenchSessionSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainDb { get; }
    protected abstract string MainConnectionString { get; }

    private const string Product = "SessionWrapperProduct";
    private const string Table = "sess_wrapper_t";
    private IDbConnection _connection = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        _connection.Open();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        if (_connection == null) return;
        try { Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`"); }
        finally { _connection.Close(); _connection.Dispose(); }
    }

    [SetUp]
    public void DropTheTable() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`");

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private object Scalar(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static string Json(bool withB) =>
        "[{ \"Name\": \"`" + Table + "`\", \"Engine\": \"InnoDB\", \"Columns\": ["
        + " { \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false },"
        + " { \"Name\": \"`a`\", \"DataType\": \"INT\", \"Nullable\": true }"
        + (withB ? ", { \"Name\": \"`b`\", \"DataType\": \"INT\", \"Nullable\": true }" : "") + " ],"
        + " \"Indexes\": [ { \"Name\": \"`pk_" + Table + "`\", \"IndexColumns\": \"`id`\", \"PrimaryKey\": true, \"Unique\": true } ] }]";

    // On one connection throughout, as a host holding a connection would call it.
    private void Quench(MySqlQuenchSession session, bool withB)
    {
        using var cmd = _connection.CreateCommand();
        session.Apply(cmd);
        cmd.CommandTimeout = 300;
        cmd.CommandText = $"CALL SchemaSmith_TableQuench('{Product}', '{MainDb}', '{Json(withB).Replace("'", "''")}', 0, 0, 0)";
        cmd.ExecuteNonQuery();
    }

    private bool ColumnBExists() => Convert.ToInt64(Scalar(
        $"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND COLUMN_NAME = 'b'")) == 1;

    [Test]
    public void TheDestructivePolicyTheCallerSets_ReachesTheTable_AndTheNextCallsPolicyReplacesIt()
    {
        Quench(new MySqlQuenchSession(), withB: true);
        Exec($"INSERT INTO `{MainDb}`.`{Table}` (id, a, b) VALUES (1, 1, 1)");

        var refused = Assert.Catch(() => Quench(new MySqlQuenchSession { Destructive = DestructivePolicy.From("fail", null) }, withB: false));
        Assert.Multiple(() =>
        {
            Assert.That(refused?.Message, Does.Contain("Destructive change refused"));
            Assert.That(ColumnBExists(), Is.True, "the refused drop left the column");
        });

        // Same connection: the fail set above must not survive into a call that sets allow.
        Quench(new MySqlQuenchSession { Destructive = DestructivePolicy.From("allow", null) }, withB: false);
        Assert.That(ColumnBExists(), Is.False, "allow, set for this call, let the drop through");
    }

    // A deploy changes database with USE on the connection it holds, then hands the connection back to the pool. The
    // policy set for a call must hold across the USE, and must not reach whoever opens that pooled connection next.
    [Test]
    public void ThePolicySetForACall_HoldsAfterAUse_AndDoesNotReachTheNextPooledOpen()
    {
        Quench(new MySqlQuenchSession(), withB: true);
        Exec($"INSERT INTO `{MainDb}`.`{Table}` (id, a, b) VALUES (1, 1, 1)");
        var pooled = new MySqlConnector.MySqlConnectionStringBuilder(MainConnectionString) { Pooling = true }.ConnectionString;

        object firstSession;
        using (var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(pooled))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;
            new MySqlQuenchSession { Destructive = DestructivePolicy.From("fail", null) }.Apply(cmd);
            cmd.CommandText = "USE information_schema";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"USE `{MainDb}`";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"CALL SchemaSmith_TableQuench('{Product}', '{MainDb}', '{Json(false).Replace("'", "''")}', 0, 0, 0)";
            Exception refused = null;
            try { cmd.ExecuteNonQuery(); }
            // prepush-allow: generic-catch -- the refusal is whatever the driver raises; its message is asserted below
            catch (Exception e) { refused = e; }
            Assert.That(refused, Is.Not.Null, "the fail policy set before the USE did not hold: the drop ran");
            Assert.That(refused.Message, Does.Contain("Destructive change refused"));
            Assert.That(ColumnBExists(), Is.True, "the refused drop left the column");
            cmd.CommandText = "SELECT CONNECTION_ID()";
            firstSession = cmd.ExecuteScalar();
            cmd.CommandText = "USE information_schema";
            cmd.ExecuteNonQuery();
        }

        using (var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(pooled))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT CONNECTION_ID()";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(firstSession), "Precondition: the pool handed back the same server session");
            cmd.CommandText = "SELECT @schemasmith_destructive_policy";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(DBNull.Value), "a pooled connection carried the previous caller's destructive policy");
        }
        MySqlConnector.MySqlConnection.ClearPool(new MySqlConnector.MySqlConnection(pooled));
    }

    [Test]
    public void TheWrapperKeepsEverySettingTheCallerSet()
    {
        var session = new MySqlQuenchSession
        {
            RebuildPolicy = new RebuildPolicy { Mode = "THRESHOLD", Threshold = 7, OnOrderMismatch = true },
            OnlineApply = "PREFER",
            Destructive = DestructivePolicy.From("warn", ["db.t.c"]),
            CaptureWouldDrop = true,
            DropPeriodsRemovedFromProduct = true,
            DropForeignKeysRemovedFromProduct = false,
        };
        Quench(session, withB: true);

        Assert.Multiple(() =>
        {
            Assert.That(Scalar("SELECT @ss_rebuild_policy_mode"), Is.EqualTo("THRESHOLD"), "the wrapper reset the rebuild policy");
            Assert.That(Convert.ToInt64(Scalar("SELECT @ss_rebuild_policy_threshold")), Is.EqualTo(7));
            Assert.That(Convert.ToInt64(Scalar("SELECT @ss_rebuild_policy_on_order_mismatch")), Is.EqualTo(1));
            Assert.That(Scalar("SELECT @ss_online_apply"), Is.EqualTo("PREFER"));
            Assert.That(Convert.ToInt64(Scalar("SELECT @ss_drop_foreign_keys_removed")), Is.EqualTo(0));
            Assert.That(Scalar("SELECT @schemasmith_destructive_policy"), Is.EqualTo("warn"));
            Assert.That(Scalar("SELECT @schemasmith_accept_destructive"), Is.EqualTo(";db.t.c;"));
        });
    }
}
