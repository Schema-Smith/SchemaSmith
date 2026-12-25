// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
public class DuplicateDeclarationsTests : DuplicateDeclarationsSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "DuplicateDeclarationsProduct";

    private static readonly string[] FoldedWhateverTheSetting = ["column", "index", "foreign key", "check constraint", "full-text index", "event"];

    // Table names follow the server's setting; these names never tell case apart.
    protected override IReadOnlyCollection<string> OneNameWhateverTheCase =>
        Convert.ToInt32(Scalar("SELECT @@lower_case_table_names")) == 0 ? FoldedWhateverTheSetting : [.. FoldedWhateverTheSetting, "table", "sequence"];

    // MariaDB compares event names without accents, and keeps every other name apart.
    protected override IReadOnlyCollection<string> OneNameWhateverTheAccent => ["event"];

    protected override IReadOnlyList<string> KnownGaps => ["period"];

    protected override IReadOnlyList<Kind> Kinds =>
    [
        .. KindsOfEveryEngine(),
        InTable("full-text index", "FullTextIndexes", h => h.Json(("Columns", h.Content == 0 ? "x" : "y")), () => [Column("x", "TEXT"), Column("y", "TEXT")]),
        InFiles("event", "Events", h => h.Json(("ScheduleType", "EVERY"), ("Interval", $"{h.Content + 1} DAY"), ("Status", "DISABLE"), ("Definition", "SELECT 1"))),
        InFiles("sequence", "Sequences", h => h.Json(("Increment", h.Content + 1)))
    ];

    // With lower_case_table_names 0 the two are two triggers. With 1 the server creates both and drops one on the redeploy.
    [Test]
    public void TwoTriggerScriptsThatDifferOnlyInCase_AreRefusedWhereTheServerWouldLoseOne_AndDeployElsewhere()
    {
        WritePackage("""{ "FolderPath": "Triggers", "QuenchSlot": "AfterTablesObjects" }""", "Triggers");
        WriteFile("Tables", $"{Prefix}_t_trg.json", TableFile($"{Prefix}_t_trg").Json.ToString());
        foreach (var (name, when) in new[] { ("Nme", "INSERT"), ("nme", "UPDATE") })
            WriteFile("Triggers", $"{when}.sql", $"CREATE OR REPLACE TRIGGER {Prefix}_{name} BEFORE {when} ON {Prefix}_t_trg FOR EACH ROW SET NEW.a = 1");
        string Triggers() => Convert.ToString(Scalar($"SELECT GROUP_CONCAT(TRIGGER_NAME, ' ', EVENT_MANIPULATION ORDER BY EVENT_MANIPULATION) FROM INFORMATION_SCHEMA.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME LIKE '{Prefix}%'"));

        if (Convert.ToInt32(Scalar("SELECT @@lower_case_table_names")) == 0)
        {
            Deploy(skipUnchanged: false);
            Deploy(skipUnchanged: false);
            Assert.That(Triggers(), Is.EqualTo($"{Prefix}_Nme INSERT,{Prefix}_nme UPDATE"));
            return;
        }

        var refused = Deploy(expectSuccess: false);
        Assert.That(string.Join("\n", refused.Log), Does.Contain($"'{Prefix}_Nme'").And.Contain($"'{Prefix}_nme'").And.Contain("loses one of the two"));
        Assert.That(ObjectCount(), Is.Zero, "a refused deploy must not create anything");
    }

    protected override long ObjectCount() => Count($"""
        SELECT (SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME LIKE '{Prefix}%')
             + (SELECT COUNT(*) FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = DATABASE() AND EVENT_NAME LIKE '{Prefix}%')
        """);

    protected override void DropObjects()
    {
        Exec("SET FOREIGN_KEY_CHECKS = 0");
        try
        {
            foreach (var drop in Drops()) Exec(drop);
        }
        finally
        {
            Exec("SET FOREIGN_KEY_CHECKS = 1");
        }
    }

    private List<string> Drops()
    {
        using var command = Connection.CreateCommand();
        command.CommandText = $"""
            SELECT CONCAT('DROP ', IF(TABLE_TYPE = 'SEQUENCE', 'SEQUENCE', 'TABLE'), ' `', TABLE_NAME, '`') FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME LIKE '{Prefix}%'
            UNION ALL SELECT CONCAT('DROP EVENT `', EVENT_NAME, '`') FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = DATABASE() AND EVENT_NAME LIKE '{Prefix}%'
            """;
        var drops = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) drops.Add(reader.GetString(0));
        return drops;
    }
}
