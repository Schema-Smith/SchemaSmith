// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Domain.Settings;
using Schema.Settings;
using Schema.Utility;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// The settings catalog against the server it describes: on a server of exactly the version a catalog entry was captured
/// from, every setting the server lists is in the catalog with what the server says it takes, and nothing the catalog lists
/// for that version is missing. Patch releases add and change settings, so another patch of the same major is reported, not
/// compared; the catalog is recaptured each release (pre-release checklist).
/// </summary>
public abstract class SettingCatalogLiveSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainConnectionString { get; }

    private sealed record Live(string Type, string Unit, string Min, string Max, string[] Values, bool? Restart);

    [Test]
    public void TheCatalog_DescribesThisServer()
    {
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        var key = SettingCatalog.VersionKey(Platform, TargetVersionDetector.Detect(cmd, Platform).ServerComparable);
        Assert.That(key, Is.Not.Null, $"the catalog has no capture for this {Platform} server: run scripts/settings-catalog/capture.py for its version");
        var exact = Scalar(cmd, Platform switch
        {
            Platform.PostgreSQL => "SHOW server_version",
            Platform.SqlServer => "SELECT CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(30))",
            _ => "SELECT VERSION()"
        }).Split(' ')[0];
        var samePatch = exact == SettingCatalog.CapturedFrom(Platform, key);

        var (scope, kind, live) = Read(cmd);
        var listed = SettingCatalog.Settings(Platform, scope, kind).Where(s => s.On(key) != null).ToDictionary(s => s.Name, s => s.On(key)!, StringComparer.OrdinalIgnoreCase);
        // A setting an extension or a plugin registers is that library's, not the server's: an extension's is named after it
        // with a dot, and a plugin's with an underscore (parsec_iterations, once another fixture has installed parsec).
        var plugins = InstalledPlugins(cmd);
        var unlisted = live.Keys.Where(n => !listed.ContainsKey(n) && !n.Contains('.')
                                            && !plugins.Any(p => n.StartsWith(p + "_", StringComparison.OrdinalIgnoreCase))).OrderBy(n => n).ToList();
        if (!samePatch)
        {
            TestContext.Out.WriteLine($"{Platform} {exact}: the {key} catalog was captured from {SettingCatalog.CapturedFrom(Platform, key)}, " +
                                      $"so it is not compared; {unlisted.Count} setting(s) here are not in it.");
            return;
        }
        var missing = listed.Keys.Where(n => !live.ContainsKey(n)).OrderBy(n => n).ToList();
        var differ = live.Where(l => listed.ContainsKey(l.Key)).Select(l => (l.Key, Live: l.Value, Listed: listed[l.Key]))
            .Where(x => !Same(x.Live, x.Listed))
            .Select(x => $"{x.Key}: server {Describe(x.Live)}, catalog {Describe(x.Listed)}").ToList();
        Assert.Multiple(() =>
        {
            Assert.That(unlisted, Is.Empty, "settings this server lists that the catalog does not");
            Assert.That(missing, Is.Empty, "settings the catalog lists that this server does not");
            Assert.That(differ, Is.Empty, "settings whose domain differs");
        });
    }

    private static bool Same(Live live, SettingDomain listed) =>
        live.Type == listed.Type && live.Unit == listed.Unit && live.Min == listed.Min && live.Max == listed.Max
        && (live.Values ?? []).SequenceEqual(listed.Values ?? []) && (live.Restart == null || live.Restart == listed.Restart);

    private static string Describe(Live l) => $"{l.Type}/{l.Unit}/{l.Min}..{l.Max}/{string.Join("|", l.Values ?? [])}/{l.Restart}";
    private static string Describe(SettingDomain d) => $"{d.Type}/{d.Unit}/{d.Min}..{d.Max}/{string.Join("|", d.Values ?? [])}/{d.Restart}";

    private static string Blank(string s) => string.IsNullOrEmpty(s) ? null : s;

    // The server kind of each engine, read as scripts/settings-catalog/capture.py reads it.
    private (SettingScope, string, Dictionary<string, Live>) Read(IDbCommand cmd)
    {
        var live = new Dictionary<string, Live>(StringComparer.OrdinalIgnoreCase);
        switch (Platform)
        {
            case Platform.PostgreSQL:
                foreach (var r in Rows(cmd, "SELECT name, vartype, COALESCE(unit,''), COALESCE(min_val,''), COALESCE(max_val,''), " +
                                            "COALESCE(array_to_string(enumvals, '|'),''), context FROM pg_settings WHERE context <> 'internal'"))
                    live[r[0]] = new Live(Blank(r[1]), Blank(r[2]), Blank(r[3]), Blank(r[4]), r[5].Length > 0 ? r[5].Split('|') : null, r[6] == "postmaster");
                return (SettingScope.Server, SettingKinds.Parameter, live);
            case Platform.MariaDb:
                foreach (var r in Rows(cmd, "SELECT VARIABLE_NAME, VARIABLE_TYPE, COALESCE(NUMERIC_MIN_VALUE,''), COALESCE(NUMERIC_MAX_VALUE,''), " +
                                            "COALESCE(ENUM_VALUE_LIST,''), READ_ONLY FROM information_schema.SYSTEM_VARIABLES WHERE VARIABLE_SCOPE <> 'SESSION ONLY'"))
                    live[r[0].ToLowerInvariant()] = new Live(Blank(r[1].ToLowerInvariant()), null, Blank(r[2]), Blank(r[3]), r[4].Length > 0 ? r[4].Split(',') : null, r[5] == "YES");
                return (SettingScope.Server, SettingKinds.Variable, live);
            case Platform.MySQL:
                var ranges = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var r in Rows(cmd, "SELECT VARIABLE_NAME, COALESCE(MIN_VALUE,''), COALESCE(MAX_VALUE,'') FROM performance_schema.variables_info"))
                        ranges[r[0]] = r[1] == "0" && r[2] == "0" ? ("", "") : (r[1], r[2]);
                }
                catch (System.Data.Common.DbException) { /* MySQL 5.7 publishes no ranges. */ }
                var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var r in Rows(cmd, "SELECT VARIABLE_NAME, DATA_TYPE FROM performance_schema.variables_metadata"))
                        types[r[0]] = r[1].ToLowerInvariant();
                }
                catch (System.Data.Common.DbException) { /* Only the newest servers have it. */ }
                foreach (var r in Rows(cmd, "SHOW GLOBAL VARIABLES"))
                {
                    var (min, max) = ranges.GetValueOrDefault(r[0], ("", ""));
                    live[r[0].ToLowerInvariant()] = new Live(types.GetValueOrDefault(r[0]), null, Blank(min), Blank(max), null, null);
                }
                return (SettingScope.Server, SettingKinds.Variable, live);
            default:
                foreach (var r in Rows(cmd, "SELECT name, CAST(minimum AS NVARCHAR(30)), CAST(maximum AS NVARCHAR(30)), CAST(is_dynamic AS INT) FROM sys.configurations"))
                    live[r[0]] = new Live("integer", null, r[1], r[2], null, r[3] == "0");
                return (SettingScope.Server, SettingKinds.Configuration, live);
        }
    }

    // The plugins loaded from a library rather than built into the server.
    private List<string> InstalledPlugins(IDbCommand cmd) =>
        Platform == Platform.MariaDb
            ? Rows(cmd, "SELECT PLUGIN_NAME FROM information_schema.PLUGINS WHERE PLUGIN_LIBRARY IS NOT NULL").Select(r => r[0]).ToList()
            : [];

    private static string Scalar(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    private static List<string[]> Rows(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        var rows = new List<string[]>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i)) ?? "").ToArray());
        return rows;
    }
}
