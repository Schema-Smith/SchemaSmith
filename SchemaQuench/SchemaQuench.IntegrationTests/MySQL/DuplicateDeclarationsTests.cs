// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[TestFixture]
public class DuplicateDeclarationsTests : DuplicateDeclarationsMySqlFamilySharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ProductName => "DuplicateDeclarationsProduct";

    private static readonly string[] FoldedWhateverTheSetting = ["column", "index", "foreign key", "check constraint", "full-text index", "event"];

    // Table names follow the server's setting; these names never tell case apart.
    protected override IReadOnlyCollection<string> OneNameWhateverTheCase =>
        Convert.ToInt32(Scalar("SELECT @@lower_case_table_names")) == 0 ? FoldedWhateverTheSetting : [.. FoldedWhateverTheSetting, "table"];

    // MySQL compares event names without accents, from 8.0 foreign-key names too, and keeps every other name apart.
    protected override IReadOnlyCollection<string> OneNameWhateverTheAccent =>
        Convert.ToString(Scalar("SELECT VERSION()")).StartsWith("5.", StringComparison.Ordinal) ? ["event"] : ["foreign key", "event"];

    protected override IReadOnlyList<Kind> Kinds =>
    [
        .. KindsOfEveryEngine(),
        InTable("full-text index", "FullTextIndexes", h => h.Json(("Columns", h.Content == 0 ? "x" : "y")), () => [Column("x", "TEXT"), Column("y", "TEXT")]),
        InFiles("event", "Events", h => h.Json(("ScheduleType", "EVERY"), ("Interval", $"{h.Content + 1} DAY"), ("Status", "DISABLE"), ("Definition", "SELECT 1")))
    ];

    protected override bool KeepsTriggersThatDifferInCase => Convert.ToString(Scalar("SELECT VERSION()")).StartsWith("5.", StringComparison.Ordinal);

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
