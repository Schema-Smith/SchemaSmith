// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.UnitTests;

/// <summary>
/// Covers the end-of-work-unit ChangeAudit drain's best-effort contract at the
/// <see cref="ChangeAuditReader"/> boundary. The drain runs in the quench's
/// <c>finally</c> on the shared table connection; its documented contract is that an audit-read
/// failure must NEVER disrupt the run. A broken/closed connection surfaces as
/// <see cref="InvalidOperationException"/> ("Connection is not open") — not a
/// <see cref="DbException"/> — so the swallow must be broad enough to cover it, otherwise the
/// drain masks the real result and fails an otherwise-successful quench under concurrency.
/// </summary>
[TestFixture]
public class ChangeAuditReaderTests
{
    private static IDbCommand CommandWhoseReaderThrows(Exception error)
    {
        var cmd = Substitute.For<IDbCommand>();
        cmd.When(c => c.ExecuteReader()).Do(_ => throw error);
        return cmd;
    }

    [TestCase(Platform.PostgreSQL)]
    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void ReadAndDrain_BrokenConnection_ReturnsNullInsteadOfThrowing(Platform platform)
    {
        // "Connection is not open" from a connection reset under concurrency (Npgsql throws
        // InvalidOperationException, not a DbException). The best-effort drain must swallow it.
        var cmd = CommandWhoseReaderThrows(new InvalidOperationException("Connection is not open"));

        IReadOnlyList<ChangeAuditRow> rows = null;
        Assert.DoesNotThrow(() => rows = ChangeAuditReader.ReadAndDrain(platform, cmd));
        Assert.That(rows, Is.Null, "A broken connection during the best-effort drain must leave the run not-instrumented, not throw.");
    }

    [Test]
    public void ReadAndDrain_MissingAuditTable_ReturnsNull()
    {
        // Regression guard on the pre-existing DbException path (audit table absent / kindling
        // suppressed) — must still return null.
        var cmd = CommandWhoseReaderThrows(new TestDbException("relation \"SchemaSmith\".\"ChangeAudit\" does not exist"));

        IReadOnlyList<ChangeAuditRow> rows = null;
        Assert.DoesNotThrow(() => rows = ChangeAuditReader.ReadAndDrain(Platform.PostgreSQL, cmd));
        Assert.That(rows, Is.Null);
    }

    // A missing table was reported as a missing SELECT right. SQL Server and MySQL hide a table from an account with no right
    // on it, so a table that is not seen may be either.
    [TestCase(Platform.SqlServer, 0L, true)]
    [TestCase(Platform.PostgreSQL, 0L, true)]
    [TestCase(Platform.MySQL, 0L, true)]
    [TestCase(Platform.MySQL, 1L, false)]
    public void Remedy_SaysWhetherTheTableIsThere(Platform platform, long tables, bool missing)
    {
        var cmd = Substitute.For<IDbCommand>();
        cmd.ExecuteScalar().Returns(tables);

        var remedy = ChangeAuditReader.Remedy(platform, cmd);

        Assert.Multiple(() =>
        {
            Assert.That(remedy, Does.Contain("SELECT on"));
            Assert.That(remedy.Contains("is missing") && remedy.Contains("KindleTheForge"), Is.EqualTo(missing), remedy);
        });
    }

    [Test]
    public void Remedy_WhenTheServerCannotBeAsked_NamesTheGrant()
    {
        foreach (var error in new Exception[] { new TestDbException("current transaction is aborted"), new InvalidOperationException("Connection is not open") })
        {
            var cmd = Substitute.For<IDbCommand>();
            cmd.ExecuteScalar().Returns(_ => throw error);

            Assert.That(ChangeAuditReader.Remedy(Platform.PostgreSQL, cmd), Is.EqualTo("Grant this account SELECT on SchemaSmith's ChangeAudit table."));
        }
    }

    // A recycled session id carries the rows of the session that last had it; deleting only this session's rows before
    // the work unit writes any is what keeps them out of its summary.
    [TestCase(Platform.SqlServer, "@@SPID")]
    [TestCase(Platform.PostgreSQL, "pg_backend_pid()")]
    [TestCase(Platform.MySQL, "CONNECTION_ID()")]
    [TestCase(Platform.MariaDb, "CONNECTION_ID()")]
    public void DiscardStale_DeletesOnlyThisSessionsRows(Platform platform, string sessionFunction)
    {
        var cmd = Substitute.For<IDbCommand>();
        var executed = new List<string>();
        cmd.When(c => c.ExecuteNonQuery()).Do(_ => executed.Add(cmd.CommandText));

        ChangeAuditReader.DiscardStale(platform, cmd);

        Assert.That(executed, Has.Count.EqualTo(1));
        Assert.That(executed[0], Does.Contain("DELETE FROM").And.Contains("ChangeAudit").And.EndsWith($"= {sessionFunction}"));
    }

    // On SQL Server a missing table is not an exception the reader can catch: the table connection turns the error into an
    // info message that the run logs as a failure. The delete is skipped when the table is not there.
    [Test]
    public void DiscardStale_SqlServer_ChecksTheTableExistsBeforeDeleting()
    {
        var cmd = Substitute.For<IDbCommand>();
        var executed = new List<string>();
        cmd.When(c => c.ExecuteNonQuery()).Do(_ => executed.Add(cmd.CommandText));

        ChangeAuditReader.DiscardStale(Platform.SqlServer, cmd);

        // And only for a login that may delete there: SQL Server reports a refused DELETE as an error message on the connection.
        Assert.That(executed.Single(), Does.StartWith("IF OBJECT_ID(N'SchemaSmith.ChangeAudit', N'U') IS NOT NULL AND HAS_PERMS_BY_NAME(N'SchemaSmith.ChangeAudit', N'OBJECT', N'DELETE') = 1 DELETE FROM"));
    }

    [Test]
    public void DiscardStale_MissingAuditTable_DoesNotThrow()
    {
        // Before the first kindle the table does not exist, and then there is nothing stale to discard.
        var cmd = Substitute.For<IDbCommand>();
        cmd.When(c => c.ExecuteNonQuery()).Do(_ => throw new TestDbException("Invalid object name 'SchemaSmith.ChangeAudit'."));

        Assert.DoesNotThrow(() => ChangeAuditReader.DiscardStale(Platform.SqlServer, cmd));
    }

    private static IDbCommand CommandReturningOneRow(List<string> selects, List<string> nonQueries, Exception onNonQuery = null)
    {
        var reader = Substitute.For<IDataReader>();
        reader.Read().Returns(true, false);
        reader.FieldCount.Returns(6);
        reader.GetString(0).Returns("column");
        reader.GetString(1).Returns("t.note");
        reader.GetString(2).Returns("altered");
        reader.GetString(3).Returns("instant");
        reader.GetString(4).Returns("detail");
        reader.GetValue(5).Returns(3L);
        reader.IsDBNull(Arg.Any<int>()).Returns(false);
        var cmd = Substitute.For<IDbCommand>();
        cmd.Parameters.Returns(Substitute.For<IDataParameterCollection>());
        cmd.ExecuteReader().Returns(_ => { selects.Add(cmd.CommandText); return reader; });
        cmd.When(c => c.ExecuteNonQuery()).Do(_ =>
        {
            nonQueries.Add(cmd.CommandText);
            if (onNonQuery != null) throw onNonQuery;
        });
        return cmd;
    }

    // An account that may read the audit but not delete from it still gets the rows it read: a refused DELETE was taken
    // for a failed read, which a drift check reported as "the change audit could not be read".
    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    [TestCase(Platform.MySQL)]
    public void ReadAndDrain_WhenTheDeleteIsRefused_StillReturnsTheRowsRead(Platform platform)
    {
        var cmd = CommandReturningOneRow([], [], new TestDbException("DELETE command denied"));

        var rows = ChangeAuditReader.ReadAndDrain(platform, cmd);

        Assert.That(rows, Is.Not.Null, "the rows read were discarded because the DELETE after them was refused");
        Assert.That(rows.Single().ObjectName, Is.EqualTo("t.note"));
    }

    // A drift check deletes nothing: its transaction is rolled back, and a preview account needs no DELETE right.
    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    [TestCase(Platform.MySQL)]
    public void ReadAndDrain_WithoutDrain_SendsNoDelete(Platform platform)
    {
        var nonQueries = new List<string>();
        var cmd = CommandReturningOneRow([], nonQueries);

        var rows = ChangeAuditReader.ReadAndDrain(platform, cmd, afterId: 7, drain: false);

        Assert.That(rows, Has.Count.EqualTo(1));
        Assert.That(nonQueries, Is.Empty, "a DELETE was sent although the read was told not to drain");
    }

    // Rows an earlier session left under a recycled session id sit below the watermark taken when this work unit started.
    [TestCase(Platform.SqlServer, "WHERE SessionId = @@SPID AND Id > 41 ORDER BY Id")]
    [TestCase(Platform.PostgreSQL, "WHERE \"SessionId\" = pg_backend_pid() AND \"Id\" > 41 ORDER BY \"Id\"")]
    [TestCase(Platform.MySQL, "WHERE SessionId = CONNECTION_ID() AND Id > 41 ORDER BY Id")]
    public void ReadAndDrain_AboveAWatermark_ReadsOnlyThisSessionsRowsAboveIt(Platform platform, string expected)
    {
        var selects = new List<string>();
        var cmd = CommandReturningOneRow(selects, []);

        ChangeAuditReader.ReadAndDrain(platform, cmd, afterId: 41);

        Assert.That(selects.First(), Does.EndWith(expected));
    }

    private sealed class TestDbException : DbException
    {
        public TestDbException(string message) : base(message) { }
    }

    // A foreign key another deploy set aside, and still has to put back, is recorded only as waiting; the reason says why.
    [TestCase("waiting", null, "setAsideByARunningDeploy")]
    [TestCase("created", null, null)]
    [TestCase("wouldCreate", null, null)]
    // A foreign key a stopped run recorded disabled or not trusted (not validated, not enforced) comes back stronger than it was.
    [TestCase("created", "restoredStrongerThanRecorded", "restoredStrongerThanRecorded")]
    [TestCase("wouldCreate", "restoredStrongerThanRecorded", "restoredStrongerThanRecorded")]
    [TestCase("created", "something else", null)]
    public void AForeignKeyRow_CarriesItsReason(string action, string detail, string reason) =>
        Assert.That(ChangeAuditReader.ReasonFor(action, detail), Is.EqualTo(reason));
}
