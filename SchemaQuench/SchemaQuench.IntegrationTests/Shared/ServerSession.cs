// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>Ends another session at the server, as an administrator would.</summary>
internal static class ServerSession
{
    /// <summary>
    /// Ends the session and waits until the server has let it go. KILL and pg_terminate_backend return first, and the ended
    /// session's own client can see the failure first too, while the session still holds its locks: tens of milliseconds
    /// on an idle SQL Server, seconds when tempdb is busy. SQL Server gives a new session the lowest free id, so the wait is for the session that
    /// was there, not for the id.
    /// </summary>
    public static void End(IDbCommand command, Platform platform, long id)
    {
        var postgres = platform.GetBasePlatform() == Platform.PostgreSQL;
        var started = postgres ? "CAST(backend_start AS text)" : "CONVERT(VARCHAR(30), login_time, 121)";
        var session = postgres ? $"FROM pg_stat_activity WHERE pid = {id}" : $"FROM sys.dm_exec_sessions WHERE session_id = {id}";
        command.CommandText = $"SELECT {started} {session}";
        var start = Convert.ToString(command.ExecuteScalar());
        command.CommandText = postgres ? $"SELECT pg_terminate_backend({id})" : $"KILL {id}";
        command.ExecuteNonQuery();
        command.CommandText = $"SELECT COUNT(*) {session} AND {started} = '{start}'";
        var waited = Stopwatch.StartNew();
        while (Convert.ToInt32(command.ExecuteScalar()) != 0)
        {
            Assert.That(waited.Elapsed, Is.LessThan(TimeSpan.FromSeconds(60)), $"setup: session {id} was ended and is still there");
            Thread.Sleep(20);
        }
    }
}
