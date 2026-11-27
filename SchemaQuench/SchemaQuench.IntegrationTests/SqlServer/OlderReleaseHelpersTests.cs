// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class OlderReleaseHelpersTests : OlderReleaseHelpersSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ServerDatabase => "master";
    protected override string FixtureFile => "SqlServer.sql";
    protected override string CapturedOn => "SQL Server 2022";
    protected override bool ServerTakesTheCapture(System.Data.IDbConnection admin, out string serverVersion)
    {
        using var cmd = admin.CreateCommand();
        cmd.CommandText = "SELECT CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(50))";
        serverVersion = cmd.ExecuteScalar()?.ToString() ?? "";
        return int.TryParse(serverVersion.Split('.')[0], out var major) && major >= 16;
    }
    protected override string ViewScript(string view, int value) => $"CREATE OR ALTER VIEW dbo.{view} AS SELECT {value} AS x";

    protected override string TableJson(string table, params string[] columns) => $$"""
        { "Schema": "[dbo]", "Name": "[{{table}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT IDENTITY(1, 1)", "Nullable": false }{{string.Concat(columns.Select(c => $", {{ \"Name\": \"[{c}]\", \"DataType\": \"INT\", \"Nullable\": true }}"))}} ],
          "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
        """;
    protected override string TableFileName(string table) => $"dbo.{table}.json";
    protected override string TableCountSql(string database, string table) => $"SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = '{table}'";
    protected override string StampSql(string database) => "SELECT TOP 1 [Stamp] FROM [SchemaSmith].[KindleStamp]";

    protected override void CreateLeastPrivilegeAccount(string password) => Exec($"""
        CREATE LOGIN [{LeastPrivilegeLogin}] WITH PASSWORD = '{password}', CHECK_POLICY = OFF;
        CREATE USER [{LeastPrivilegeLogin}] FOR LOGIN [{LeastPrivilegeLogin}];
        GRANT SELECT, INSERT, UPDATE ON SCHEMA::dbo TO [{LeastPrivilegeLogin}];
        GRANT CREATE TABLE TO [{LeastPrivilegeLogin}];
        GRANT EXECUTE ON SCHEMA::dbo TO [{LeastPrivilegeLogin}];
        GRANT SELECT, INSERT, DELETE ON SchemaSmith.CompletedMigrationScripts TO [{LeastPrivilegeLogin}];
        """);

    protected override string DropLeastPrivilegeAccountSql => $"IF SUSER_ID('{LeastPrivilegeLogin}') IS NOT NULL DROP LOGIN [{LeastPrivilegeLogin}]";

    private static readonly Regex Go = new(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    protected override IEnumerable<string> Statements(string script) =>
        Go.Split(script.Replace("\r\n", "\n")).Select(s => s.Trim()).Where(s => s.Split('\n').Any(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("--", StringComparison.Ordinal)));
}
