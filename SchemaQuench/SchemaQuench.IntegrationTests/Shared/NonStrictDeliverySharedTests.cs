// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.IntegrationTests.Shared;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A delivery to a server whose <c>sql_mode</c> is not strict. There the server stores a question mark for a character that the
/// column's character set lacks, with a warning that nobody reads. A deploy takes the mode of the server, so the test changes that.
/// </summary>
[Category("ServerGlobal")]
public abstract class NonStrictDeliverySharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "NonStrictDeliveryProduct";
    protected override bool ExpectedFailuresMustFail => true;

    private ServerGlobalGuard _alone;
    private string _serverMode;
    private string Row => $"`{MainDb}`.nsd_row";

    [SetUp]
    public void TurnStrictModeOff()
    {
        _alone = ServerGlobalGuard.Exclusive(Platform, MainConnectionString, "sql_mode");
        _serverMode = Scalar("SELECT @@GLOBAL.sql_mode").ToString();
        Exec("SET GLOBAL sql_mode = ''");
        Exec($"DROP TABLE IF EXISTS {Row}");
    }

    [TearDown]
    public void RestoreTheServersMode()
    {
        if (_serverMode != null) Exec($"SET GLOBAL sql_mode = '{_serverMode}'");
        _serverMode = null;
        _alone?.Dispose();
        _alone = null;
        Exec($"DROP TABLE IF EXISTS {Row}");
    }

    [Test]
    public void AnOffsetForADatetime_ThatTheServerLeavesOut_IsRefused()
    {
        if (!Scalar("SELECT VERSION()").ToString()!.Contains("MariaDB") && Schema.Utility.VersionHelper.ParsePatchComparable(Scalar("SELECT VERSION()").ToString(), Platform) >= 80019)
            Assert.Ignore("MySQL reads the offset from 8.0.19 on.");
        WritePackage("");
        WriteFile("Tables", "row.json", """
            { "Name": "nsd_row", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "at", "DataType": "DATETIME", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "Insert/Update" } }
            """);
        WriteFile("", "row.tabledata", """[ { "id": 1, "at": "2026-12-31T10:00:00+01:00" } ]""");

        foreach (var whatIf in new[] { true, false })
            Assert.That(Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true).Log, Has.Some.Contains("has a time with an offset in column 'at', in row 1. "), $"preview: {whatIf}");
        Assert.That(Count($"SELECT COUNT(*) FROM {Row}"), Is.Zero);
    }

    // The script was written from a column that has the character.
    [Test]
    public void AScript_WithACharacterTheTargetsCharacterSetLacks_IsRefused([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType)
    {
        void Create(string characterSet) => Exec($"CREATE TABLE {Row} (id INT PRIMARY KEY, s VARCHAR(10) CHARACTER SET {characterSet} NULL)");
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        Create("utf8mb4");
        using (var cmd = Connection.CreateCommand())
            WriteFile("After Scripts", "Populate row [ALWAYS].sql", MergeScriptHelper.BuildMergeScript(Platform, cmd, MainDb, "nsd_row", "[{\"id\":1,\"s\":\"caf\u00e9\"},{\"id\":2,\"s\":\"\u041f\"}]", "id",
                mergeUpdate: mergeType != "Insert", mergeDelete: mergeType.EndsWith("Delete", StringComparison.Ordinal), disableTriggers: false, tokenizeScripts: false, mergeFilter: null,
                mySqlServerVersionNum: (int)Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1)"), contentFileToken: "row.tabledata"));
        Exec($"DROP TABLE {Row}");
        Create("latin1");

        Assert.That(Deploy(whatIf: true).WouldFail(), Does.Contain("has a character in column s of the row where id = 2 that"));
        Assert.That(string.Join("\n", Deploy(expectSuccess: false).Log), Does.Contain("has a character in column s of the row where id = 2 that the column's character set does not have, and it would be stored as another one."));
        Assert.That(Count($"SELECT COUNT(*) FROM {Row}"), Is.Zero);
    }

    [Test]
    public void ACharacterTheColumnsCharacterSetLacks_IsRefusedByName([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values("latin1", "utf8")] string characterSet)
    {
        WritePackage("");
        WriteFile("Tables", "row.json", $$"""
            { "Name": "nsd_row", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "s", "DataType": "VARCHAR(10)", "CharacterSet": "{{characterSet}}", "Nullable": true },
                                              { "Name": "n", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "{{mergeType}}" } }
            """);
        const string held = "{ \"id\": 1, \"s\": \"caf\u00e9 ?\", \"n\": 1 }";
        void WriteRows(string second) => WriteFile("", "row.tabledata", $"[ {held}{(second == null ? "" : $", {{ \"id\": 2, \"s\": \"{second}\", \"n\": 2 }}")} ]");
        WriteRows(null);
        Deploy(deliverData: true);

        WriteRows(characterSet == "latin1" ? "\u041f\u0440\u0438" : "a\U0001F600");
        Assert.That(Deploy(whatIf: true, deliverData: true).WouldFail(), Does.Contain("has a character in column s of the row where id = 2 that the column's character set does not have"));
        var error = Deploy(expectSuccess: false, deliverData: true).Log.FirstOrDefault(l => l != null && l.Contains("Error delivering", StringComparison.Ordinal));

        Assert.That(error, Is.Not.Null, "the delivery must fail");
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain("nsd_row` has a character that its column's character set does not have, and would be stored as another one."));
            Assert.That(error, Does.Contain("The refused row: id = 2, row 2 of 2, column s. None of this delivery's rows were stored."));
            Assert.That(Count($"SELECT COUNT(*) FROM {Row}"), Is.EqualTo(1));
        });

        WriteRows("caf\u00e9");
        Deploy(deliverData: true);
        Assert.That(Count($"SELECT COUNT(*) FROM {Row} WHERE id = 2 AND s = 'caf\u00e9'"), Is.EqualTo(1), "what the character set has is stored");
        Exec($"CREATE TRIGGER `{MainDb}`.nsd_touched BEFORE UPDATE ON {Row} FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'the row was updated'");
        Deploy(deliverData: true);
    }
}
