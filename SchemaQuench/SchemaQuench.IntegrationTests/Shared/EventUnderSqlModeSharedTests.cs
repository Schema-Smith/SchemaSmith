// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using Newtonsoft.Json;
using NUnit.Framework;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// The session's sql_mode says how a string literal is read. A declared event is stored as the package holds it and left
/// alone by the next deploy under every mode, and it still takes the session's mode where it declares none.
/// </summary>
public abstract class EventUnderSqlModeSharedTests : ObjectScriptDeployFixture
{
    private const string Event = "ss_mode_event", Seen = "ss_mode_seen";
    private const string NoBackslash = "NO_BACKSLASH_ESCAPES", Body = @"SET @ss_noop = 'a\\b'";

    [SetUp]
    [TearDown]
    public void Clean()
    {
        Exec($"DROP EVENT IF EXISTS `{Event}`");
        Exec($"DROP TABLE IF EXISTS `{Seen}`");
        Exec($"DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectType = 'EVENT' AND ObjectName = '{Event}'");
    }

    private void Write(string addedMode, string comment, string eventMode = null, string more = "")
    {
        WritePackage("""{ "FolderPath": "First", "QuenchSlot": "Before" }""" + more, "First", "Last", "Events");
        WriteFile("First", "mode [ALWAYS].sql", $"SET SESSION sql_mode = CONCAT(@@SESSION.sql_mode, ',{addedMode}')");
        WriteFile("Events", Event + ".json", JsonConvert.SerializeObject(new { Name = Event, Interval = "1 YEAR", Status = "DISABLE", Description = comment, Definition = Body, SqlMode = eventMode },
            new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
    }

    private string Field(string column) => Scalar($"SELECT {column} FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = DATABASE() AND EVENT_NAME = '{Event}'")?.ToString();

    private string LiveBody()
    {
        using var command = Connection.CreateCommand();
        return MySqlEventBody.Read(command, MainDb, Event);
    }

    private static string[] EventLines(DeployResult run) => run.Log.Where(l => l.Contains($"`{Event}`")).ToArray();

    [TestCase(NoBackslash, "plain")]
    [TestCase(NoBackslash, @"under C:\temp")]
    [TestCase(NoBackslash, @"ends in C:\")]
    [TestCase(NoBackslash, "it's \"quoted\"")]
    [TestCase("ANSI_QUOTES", @"it's under C:\temp")]
    public void AnEvent_IsStoredAsDeclared_AndTheNextDeployLeavesItAlone(string mode, string comment)
    {
        Write(mode, comment);

        var first = Deploy();
        var (storedComment, body, eventMode) = (Field("EVENT_COMMENT"), LiveBody(), Field("SQL_MODE"));
        var preview = Deploy(whatIf: true);
        var second = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(EventLines(first), Has.Length.EqualTo(1), "set-up: the first deploy creates it");
            Assert.That(storedComment, Is.EqualTo(comment));
            Assert.That(body, Is.EqualTo(Body));
            Assert.That(eventMode, Does.Contain(mode), "it takes the session's mode, as one a script creates does");
            Assert.That(EventLines(preview), Is.Empty, "a preview has nothing to change");
            Assert.That(EventLines(second), Is.Empty, "the next deploy leaves it alone");
        });
    }

    // The CREATE runs under the mode the event declares, whatever the session's is.
    [TestCase("ANSI_QUOTES", NoBackslash)]
    [TestCase(NoBackslash, "STRICT_TRANS_TABLES")]
    public void AnEventThatDeclaresItsMode_KeepsItsCommentUnderThatMode(string sessionMode, string eventMode)
    {
        const string comment = @"it's under C:\temp";
        Write(sessionMode, comment, eventMode: eventMode);

        Deploy();
        var (storedComment, body, storedMode) = (Field("EVENT_COMMENT"), LiveBody(), Field("SQL_MODE"));
        var second = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(storedComment, Is.EqualTo(comment));
            Assert.That(body, Is.EqualTo(Body));
            Assert.That(storedMode, Is.EqualTo(eventMode));
            Assert.That(EventLines(second), Is.Empty, "the next deploy leaves it alone");
        });
    }

    [Test]
    public void AScriptAfterTheEvents_RunsUnderTheModeAnEarlierOneSet()
    {
        Write(NoBackslash, "plain", more: """, { "FolderPath": "Last", "QuenchSlot": "After" }""");
        WriteFile("Last", "read [ALWAYS].sql", $"CREATE TABLE `{Seen}` AS SELECT @@SESSION.sql_mode AS `mode`");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(EventLines(run), Has.Length.EqualTo(1), "set-up: the deploy creates the event");
            Assert.That(Scalar($"SELECT `mode` FROM `{Seen}`")?.ToString(), Does.Contain(NoBackslash));
        });
    }
}
