// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.PostgreSQL;

/// <summary>
/// OnlineApply builds a table's indexes the plain way when this session created the table, read from ChangeAudit rows
/// keyed by pg_backend_pid(). A pooled connection hands its backend to the next caller, so a row an earlier quench left
/// made a later, separate quench build plainly what it was asked to build online, and say nothing. Discarding the
/// session's stale rows before a quench, as SchemaQuench does at each work unit, removes them.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class ChangeAuditSessionTests
{
    private const string Table = "ca_session_t";

    [Test]
    public void ARowAnEarlierQuenchLeftOnThisBackend_NoLongerTurnsOnlineApplyOff_OnceDiscarded()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        conn.Open();
        Exec(conn, "CREATE TEMP TABLE temp_tables (\"Schema\" TEXT, \"Name\" TEXT, \"OnlineApply\" TEXT)");
        // What an earlier quench on this backend left: it created the table, and nothing drained its audit.
        Exec(conn, $"INSERT INTO \"SchemaSmith\".\"ChangeAudit\" (\"SessionId\", \"ObjectType\", \"ObjectName\", \"ActionType\") VALUES (pg_backend_pid(), 'table', 'public.{Table}', 'created')");
        try
        {
            Assert.That(Mode(conn), Is.EqualTo("OFF"), "the stale row reads as 'created by this session'");

            ChangeAuditSession.DiscardStale(Platform.PostgreSQL, conn.CreateCommand());

            Assert.That(Mode(conn), Is.EqualTo("PREFER"), "with the stale row gone, the requested OnlineApply applies");
        }
        finally
        {
            Exec(conn, $"DELETE FROM \"SchemaSmith\".\"ChangeAudit\" WHERE \"ObjectName\" = 'public.{Table}'");
        }
    }

    private static string Mode(IDbConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT \"SchemaSmith\".\"OnlineApplyMode\"('PREFER', 'public', '{Table}')";
        return Convert.ToString(cmd.ExecuteScalar());
    }

    private static void Exec(IDbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
