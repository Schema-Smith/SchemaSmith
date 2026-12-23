// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Xml.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// Counts the statements SQL Server recompiled because a temp table changed, through an Extended Events session scoped
/// to one session. Before reading, it runs a statement certain to recompile and waits for that event,
/// so an empty answer means nothing recompiled rather than that the capture had not delivered yet.
/// </summary>
internal sealed class RecompileCapture : IDisposable
{
    private readonly IDbCommand _cmd;
    private readonly string _name = $"SchemaSmithRecompile_{Guid.NewGuid():N}"[..40];

    private RecompileCapture(IDbCommand cmd, string predicate)
    {
        _cmd = cmd;
        Execute($@"
DECLARE @sql NVARCHAR(MAX) = N'CREATE EVENT SESSION [{_name}] ON SERVER
  ADD EVENT sqlserver.sql_statement_recompile (ACTION (sqlserver.database_name) WHERE ' + {predicate} + N')
  ADD TARGET package0.ring_buffer (SET max_memory = 10240) WITH (MAX_DISPATCH_LATENCY = 1 SECONDS)';
EXEC (@sql);
ALTER EVENT SESSION [{_name}] ON SERVER STATE = START;");
    }

    /// <summary>Captures what the command's own session recompiles.</summary>
    public static RecompileCapture ForThisSession(IDbCommand cmd) =>
        new(cmd, "N'sqlserver.session_id = ' + CAST(@@SPID AS NVARCHAR(10))");

    /// <summary>The statements recompiled because a temp table changed, each named by its procedure and text.</summary>
    public List<string> TempTableRecompiles()
    {
        Execute("DECLARE @n INT; SELECT @n = COUNT(*) FROM sys.objects OPTION (RECOMPILE)");
        var clock = Stopwatch.StartNew();
        var events = Events();
        while (events.All(e => e.Cause != "Option (recompile) requested"))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(30))
                Assert.Fail("the recompile capture never delivered its control event, so it cannot say nothing recompiled");
            Thread.Sleep(250);
            events = Events();
        }
        return events.Where(e => e.Cause == "Temp table changed").Select(e => (e.ObjectId, e.Offset)).Distinct().Select(Statement).Distinct().ToList();
    }

    // Read as text and parsed here: T-SQL that shreds the target reads the whole of it again for each value of each event
    // (200 events took 118 s against 0.03 s), and a deploy that recompiles a lot leaves that many.
    private List<(string Cause, int ObjectId, int Offset)> Events()
    {
        var target = (string)Read($@"
SELECT CAST(t.target_data AS NVARCHAR(MAX)) FROM sys.dm_xe_session_targets t
  JOIN sys.dm_xe_sessions s ON s.address = t.event_session_address WHERE s.name = '{_name}'");
        return XDocument.Parse(target).Root!.Elements("event").Select(e => (Data(e, "recompile_cause", "text"), Number(e, "object_id"), Number(e, "offset"))).ToList();
    }

    private static string Data(XElement e, string name, string part) =>
        e.Elements("data").FirstOrDefault(d => (string)d.Attribute("name") == name)?.Element(part)?.Value ?? "";

    private static int Number(XElement e, string name) => int.TryParse(Data(e, name, "value"), CultureInfo.InvariantCulture, out var n) ? n : 0;

    private string Statement((int ObjectId, int Offset) at) => (string)Read($@"
SELECT ISNULL(OBJECT_NAME({at.ObjectId}), '(ad hoc)') + ': ' +
       ISNULL(LTRIM(REPLACE(REPLACE(SUBSTRING(OBJECT_DEFINITION({at.ObjectId}), {at.Offset} / 2 + 1, 100), CHAR(13), ' '), CHAR(10), ' ')), '')");

    // Limited: a read that stalls fails here by name, where the deploy's own 300 s limit would let it pass for a slow test.
    private object Read(string sql)
    {
        var timeout = _cmd.CommandTimeout;
        _cmd.CommandTimeout = 30;
        _cmd.CommandText = sql;
        try
        {
            return _cmd.ExecuteScalar();
        }
        finally
        {
            _cmd.CommandTimeout = timeout;
        }
    }

    private void Execute(string sql)
    {
        _cmd.CommandText = sql;
        _cmd.ExecuteNonQuery();
    }

    public void Dispose() =>
        Execute($"IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = '{_name}') DROP EVENT SESSION [{_name}] ON SERVER");
}
