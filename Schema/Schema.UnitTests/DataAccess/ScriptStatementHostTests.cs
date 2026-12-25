// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.DataAccess;

namespace Schema.UnitTests.DataAccess;

[TestFixture]
public class ScriptStatementHostTests
{
    // Whether the session a script's stop would kill comes from this client: PROCESSLIST's HOST against USER()'s host. The
    // comparison split at the first colon, so a client on IPv6 never matched and its scripts could never be stopped.
    [TestCase("172.17.0.1:54321", "172.17.0.1", true)]
    [TestCase("localhost", "localhost", true)]
    [TestCase("::1:50432", "::1", true)]
    [TestCase("fe80::1c2b:3aff:fe4d:12:61022", "fe80::1c2b:3aff:fe4d:12", true)]
    [TestCase("[::1]:50432", "::1", true)]
    [TestCase("172.17.0.2:54321", "172.17.0.1", false)]
    [TestCase("::2:50432", "::1", false)]
    [TestCase(null, "::1", false)]
    public void TheClientHost_IsComparedWithoutItsPort(string processHost, string userHost, bool same) =>
        Assert.That(ScriptStatement.SameClientHost(processHost, userHost), Is.EqualTo(same));

    // The stop runs on a timer thread, where an exception that escapes ends the process. Any failure to stop the session is
    // the stop's outcome instead: not stopped, with the reason.
    [Test]
    public void AStopThatFailsOutsideTheDatabase_IsRecordedAsNotStopped()
    {
        var outcome = ScriptStatement.StopOrRecord(() => throw new System.InvalidCastException("a value that was not a number"), out var notStopped);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(ScriptStatement.Unstoppable));
            Assert.That(notStopped, Does.Contain("a value that was not a number"));
        });
    }

    // A session inside a procedure shows the procedure's statement, so a batch that calls one is confirmed without it.
    [TestCase("CALL p();", true)]
    [TestCase("  call p(1, 2)", true)]
    [TestCase("UPDATE t SET a = 1;\nCALL p();", true)]
    [TestCase("-- refresh\nCALL p();", true)]
    [TestCase("/* refresh */ CALL p();", true)]
    [TestCase("UPDATE t SET recall = 1;", false)]
    [TestCase("SELECT 'CALL p()';", false)]
    [TestCase("CALLBACK_TABLE_REFRESH;", false)]
    [TestCase("", false)]
    [TestCase("# refresh\nCALL p();", true)]
    [TestCase("SELECT 1;CALL`p`();", true)]
    [TestCase("/*!50003 CALL p() */;", true)]
    [TestCase("/*M!100600 CALL p() */;", true)]
    [TestCase("SELECT 'it''s'; CALL p();", true)]
    [TestCase("SELECT 'it\\'s'; CALL p();", true)]
    [TestCase("SELECT `a\\`; CALL p();", true)]
    [TestCase("SELECT 5--1; CALL p();", true)]
    [TestCase("SELECT 'x; CALL p();';", false)]
    [TestCase("SELECT \"x; CALL p();\";", false)]
    [TestCase("SELECT `x; CALL p();`;", false)]
    [TestCase("SELECT 'it''s; CALL p();';", false)]
    [TestCase("SELECT 'it\\'s; CALL p();';", false)]
    [TestCase("SELECT 1 -- ; CALL p();\n;", false)]
    [TestCase("SELECT 1 # ; CALL p();\n;", false)]
    [TestCase("SELECT 1 /* ; CALL p(); */;", false)]
    [TestCase("SELECT 1 /* ; CALL p();", false)]
    [TestCase("CALL_LOG; CALL$x; CALLé;", false)]
    public void ABatchThatCallsARoutine_IsKnownByItsCall(string batch, bool calls) =>
        Assert.That(ScriptStatement.CallsARoutine(batch), Is.EqualTo(calls));

    // The pattern that read this had a time limit, which a few megabytes of ordinary statements reached.
    [TestCase("CALL p();", true)]
    [TestCase("SELECT 1;", false)]
    public void ALongBatch_IsReadToItsEnd(string last, bool calls)
    {
        var batch = string.Concat(System.Linq.Enumerable.Repeat("; /* c */ INSERT INTO t VALUES (1)\n", 300_000)) + ";" + last;

        Assert.That(ScriptStatement.CallsARoutine(batch), Is.EqualTo(calls));
    }

    [Test]
    public void AStopAtTheClientOnly_SaysWhyTheServerWasNotStopped()
    {
        var notOurs = new ScriptTimeoutException(2, null, ScriptStatement.NotConfirmedOurs);
        var serverStopped = new ScriptTimeoutException(2, null);

        Assert.Multiple(() =>
        {
            Assert.That(notOurs.Message, Does.Contain(ScriptStatement.NotConfirmedOurs).And.Not.Contain(ScriptStatement.NoSecondConnection));
            Assert.That(notOurs.Message, Does.Contain("at the client only").And.Contain("may have gone on to run the statements after it"));
            Assert.That(notOurs.StoppedAtTheClientOnly, Is.True);
            Assert.That(serverStopped.StoppedAtTheClientOnly, Is.False);
            Assert.That(serverStopped.Message, Does.Not.Contain("client only"));
        });
    }
}
