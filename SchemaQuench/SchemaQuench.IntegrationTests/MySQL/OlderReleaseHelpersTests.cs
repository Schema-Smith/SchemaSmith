// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class OlderReleaseHelpersTests : OlderReleaseHelpersSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainConnectionString => TestConnection(Database);
    protected override string ConfigPrefix => "MySQL";
    protected override string ServerDatabase => "information_schema";
    protected override string FixtureFile => "MySQL.sql";
    protected override string CapturedOn => "MySQL 8.0.23 or later (2.8.0 patch-gates 8.0.0 to 8.0.22)";
    protected override bool ServerTakesTheCapture(System.Data.IDbConnection admin, out string serverVersion) =>
        OlderReleaseMySqlFamily.ServerAtLeast(admin, 8, 0, 23, out serverVersion);
    protected override string ViewScript(string view, int value) => $"CREATE OR REPLACE VIEW `{Database}`.{view} AS SELECT {value} AS x";

    protected override string TableJson(string table, params string[] columns) => DestructiveChangeMySqlFamily.TableJson(table, columns);
    protected override string TableFileName(string table) => $"{table}.json";
    protected override string TableCountSql(string database, string table) => OlderReleaseMySqlFamily.TableCountSql(database, table);
    protected override string StampSql(string database) => $"SELECT Stamp FROM `{database}`.SchemaSmith_KindleStamp LIMIT 1";
    protected override void CreateLeastPrivilegeAccount(string password) => Exec(OlderReleaseMySqlFamily.CreateAccount(LeastPrivilegeLogin, password, Database));
    protected override string DropLeastPrivilegeAccountSql => $"DROP USER IF EXISTS '{LeastPrivilegeLogin}'@'%'";
    protected override IEnumerable<string> Statements(string script) => OlderReleaseMySqlFamily.Statements(script);
}

/// <summary>What the MySQL and MariaDB fixtures share: the dump's statement splitting and the documented account.</summary>
internal static class OlderReleaseMySqlFamily
{
    internal static bool ServerAtLeast(System.Data.IDbConnection admin, int major, int minor, int patch, out string serverVersion)
    {
        using var cmd = admin.CreateCommand();
        cmd.CommandText = "SELECT VERSION()";
        serverVersion = cmd.ExecuteScalar()?.ToString() ?? "";
        var parts = serverVersion.Split('-')[0].Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).Concat([0, 0, 0]).Take(3).ToArray();
        return (parts[0], parts[1], parts[2]).CompareTo((major, minor, patch)) >= 0;
    }

    internal static string TableCountSql(string database, string table) =>
        $"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{database}' AND TABLE_NAME = '{table}'";

    internal static string CreateAccount(string login, string password, string database) => $"""
        CREATE USER '{login}'@'%' IDENTIFIED BY '{password}';
        GRANT SELECT, INSERT, UPDATE, CREATE ON `{database}`.* TO '{login}'@'%';
        GRANT CREATE TEMPORARY TABLES ON `{database}`.* TO '{login}'@'%';
        GRANT EXECUTE ON `{database}`.* TO '{login}'@'%';
        GRANT DELETE ON `{database}`.`SchemaSmith_CompletedMigrationScripts` TO '{login}'@'%';
        """;

    // A mysqldump script, statement by statement as the mysql client sends it: DELIMITER lines change the terminator
    // (routine bodies hold semicolons) and are not sent.
    internal static IEnumerable<string> Statements(string script)
    {
        var delimiter = ";";
        var statement = new StringBuilder();
        foreach (var raw in script.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (statement.Length == 0 && (line.Trim().Length == 0 || line.TrimStart().StartsWith("--", StringComparison.Ordinal))) continue;
            if (line.StartsWith("DELIMITER ", StringComparison.OrdinalIgnoreCase))
            {
                delimiter = line["DELIMITER ".Length..].Trim();
                continue;
            }
            if (line.EndsWith(delimiter, StringComparison.Ordinal))
            {
                statement.Append(line[..^delimiter.Length]);
                var text = statement.ToString().Trim();
                statement.Clear();
                if (text.Length > 0) yield return text;
            }
            else
                statement.Append(line).Append('\n');
        }
        if (statement.ToString().Trim().Length > 0) yield return statement.ToString().Trim();
    }
}
