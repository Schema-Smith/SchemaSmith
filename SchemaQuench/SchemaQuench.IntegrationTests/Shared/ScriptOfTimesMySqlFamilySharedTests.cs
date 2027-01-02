// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A time with a zone in a merge script for MySQL or MariaDB, in each column type that holds none. The scripts are this release's, and those the
/// released 2026.12.0 DataTongs wrote (Fixtures/OlderRelease/2026.12.0/*-TimesDataScript.sql), which users have in their packages.
/// </summary>
public abstract class ScriptOfTimesMySqlFamilySharedTests : ObjectScriptDeployFixture
{
    private const string Row = """[{"code":1,"at":"2026-12-31T10:00:00","ts":"2026-12-31T10:00:00","d":"2026-12-31","tm":"10:00:00"}]""";

    private int _patch;

    [SetUp]
    public void TheTable()
    {
        _patch = VersionHelper.ParsePatchComparable(Scalar("SELECT VERSION()")?.ToString(), Platform.MySQL) ?? 0;
        if (_patch < 80000) Assert.Ignore("MySQL 5.7 runs no merge script.");
        DropIt();
        Write("");
        Deploy();
    }

    [TearDown]
    public void DropIt() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.nkd_t");

    private void Write(string delivery)
    {
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        WriteFile("Tables", "nkd_t.json", $$"""
            { "Name": "`nkd_t`", "Columns": [ { "Name": "code", "DataType": "INT", "Nullable": false }, { "Name": "at", "DataType": "DATETIME", "Nullable": true },
                { "Name": "ts", "DataType": "TIMESTAMP", "Nullable": true }, { "Name": "d", "DataType": "DATE", "Nullable": true }, { "Name": "tm", "DataType": "TIME", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "code" } ]{{delivery}} }
            """);
    }

    private bool IsMariaDb => Platform == Platform.MariaDb;

    private string ScriptFrom(string source)
    {
        if (source != "this release")
        {
            var (server, lowest) = (IsMariaDb, source) switch { (true, "an old server") => ("MariaDb-10.2.44", 0), (true, _) => ("MariaDb-10.6.28", 100600), (_, "an old server") => ("MySQL-8.0.15", 0), _ => ("MySQL-8.4.13", 80013) };
            if (_patch < lowest) Assert.Ignore("A script that reads its rows with JSON_TABLE, which this server does not have or reads wrongly.");
            return File.ReadAllText(Path.Join(TestContext.CurrentContext.TestDirectory, "Fixtures", "OlderRelease", "2026.12.0", server + "-TimesDataScript.sql"), Encoding.UTF8);
        }
        using var cmd = Connection.CreateCommand();
        return MySqlSessionSettings.WithTimeZone(MergeScriptHelper.BuildMergeScript(Platform, cmd, MainDb, "nkd_t", Row, "code", mergeUpdate: true, mergeDelete: true, disableTriggers: false, tokenizeScripts: false,
            mergeFilter: null, mySqlServerVersionNum: _patch / 100, contentFileToken: "nkd_t.tabledata"), "+00:00");
    }

    // The session's zone is another one than UTC, which a script sets for itself and puts back.
    private DeployResult Run(string script, bool expectSuccess, bool whatIf)
    {
        WriteFile("After Scripts", "Populate nkd_t [ALWAYS].sql", $"SET SESSION time_zone = '-05:00';\n{script}\nSET SESSION time_zone = @@GLOBAL.time_zone;\n");
        return Deploy(expectSuccess: expectSuccess, whatIf: whatIf);
    }

    // The value of each column, a TIMESTAMP as its moment in UTC.
    private string Stored() => Scalar($"SELECT CONCAT_WS(' | ', at, CONVERT_TZ(ts, @@SESSION.time_zone, '+00:00'), d, tm) FROM `{MainDb}`.nkd_t")?.ToString();

    private static string WithZones(string text, string zone, params string[] columns)
    {
        foreach (var column in columns) text = text.EditedByPattern($"(\"{column}\": ?\"[^\"]*)\"", $"$1{(column == "d" && zone != "" ? "T00:00:00" : "")}{zone}\"");
        return text;
    }

    // In strict mode the server refuses such a value, and what it means is never in doubt.
    [Test]
    public void AScriptWithATimeInUtc_StoresTheTime_AndItsPreviewEndsAsTheDeploy([Values("this release", "an old server", "a new server")] string source, [Values("", "Z", "+00:00")] string zone)
    {
        var script = WithZones(ScriptFrom(source), zone, "at", "ts", "d", "tm");

        Assert.That(Run(script, expectSuccess: true, whatIf: true).WouldFail(), Is.Empty);
        Run(script, expectSuccess: true, whatIf: false);

        Assert.That(Stored(), Is.EqualTo("2026-12-31 10:00:00 | 2026-12-31 10:00:00 | 2026-12-31 | 10:00:00"));
    }

    // MySQL reads the offset from 8.0.19 on, for every type but TIME: midnight at +01:00 is the day before in UTC.
    [Test]
    public void AScriptWithAnOffset_IsRefusedWhereTheServerDoesNotReadIt_InThePreviewToo([Values("this release", "an old server", "a new server")] string source, [Values("at", "ts", "d", "tm")] string column)
    {
        var script = WithZones(ScriptFrom(source), "+01:00", column);
        var refused = IsMariaDb || _patch < 80019 || column == "tm";

        foreach (var whatIf in new[] { true, false })
            Assert.That(Run(script, expectSuccess: !refused, whatIf).Log, refused ? Has.Some.Contains($"has a time with an offset in column '{column}', in row 1. ").And.Contains("+01:00'. Take the offset off the value. No row was changed.")
                : Has.None.Contains("has a time with an offset"), $"preview: {whatIf}");

        Assert.That(Stored(), refused ? Is.Null : Is.EqualTo($"2026-12-31 {(column == "at" ? "09" : "10")}:00:00 | 2026-12-31 {(column == "ts" ? "09" : "10")}:00:00 | 2026-12-{(column == "d" ? "30" : "31")} | 10:00:00"));
    }

    [Test]
    public void AContentFileWithAZone_ForADateOrATime_IsDeliveredAsAScriptIs([Values("d", "tm")] string column, [Values("Z", "+00:00", "+01:00")] string zone, [Values("Json", "Xml")] string encoding)
    {
        Write($", \"DataDelivery\": {{ \"ContentFile\": \"t.tabledata\", \"MergeType\": \"Insert/Update\", \"ContentEncoding\": \"{encoding}\" }}");
        var rows = WithZones(Row, zone, column);
        WriteFile("", "t.tabledata", encoding == "Json" ? rows : $"<rows>{string.Concat(JsonText.ParseArray(rows).Select(r => $"<row>{string.Concat(r.Children<Newtonsoft.Json.Linq.JProperty>().Select(p => $"<c n=\"{p.Name}\">{p.Value}</c>"))}</row>"))}</rows>");
        var refused = zone == "+01:00" && (IsMariaDb || _patch < 80019 || column == "tm");
        var date = Scalar("SELECT CAST(DATE(CONVERT_TZ('2026-12-30 23:00:00', '+00:00', @@GLOBAL.time_zone)) AS CHAR)");

        foreach (var whatIf in new[] { true, false })
        {
            var run = Deploy(expectSuccess: !refused, whatIf: whatIf, deliverData: true);
            if (refused) Assert.That(run.Log, Has.Some.Contains($"has a time with an offset in column '{column}', in row 1. A {(column == "d" ? "DATE" : "TIME")} column holds no time zone"), $"preview: {whatIf}");
            else Assert.That(run.WouldFail(), Is.Empty);
        }

        Assert.That(Scalar($"SELECT CONCAT_WS(' | ', at, d, tm) FROM `{MainDb}`.nkd_t"), refused ? Is.Null : Is.EqualTo($"2026-12-31 10:00:00 | {(zone == "+01:00" ? date : "2026-12-31")} | 10:00:00"));
    }
}
