// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.MySQL;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class OlderReleaseHelpersTests : OlderReleaseHelpersSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainConnectionString => TestConnection(Database);
    protected override string ConfigPrefix => "MariaDB";
    protected override string ServerDatabase => "information_schema";
    protected override string FixtureFile => "MariaDb.sql";
    protected override string CapturedOn => "MariaDB 11.4";
    protected override bool ServerTakesTheCapture(System.Data.IDbConnection admin, out string serverVersion) =>
        OlderReleaseMySqlFamily.ServerAtLeast(admin, 11, 4, 0, out serverVersion);
    protected override string ViewScript(string view, int value) => $"CREATE OR REPLACE VIEW `{Database}`.{view} AS SELECT {value} AS x";

    protected override string TableJson(string table, params string[] columns) => DestructiveChangeMySqlFamily.TableJson(table, columns);
    protected override string TableFileName(string table) => $"{table}.json";
    protected override string TableCountSql(string database, string table) => OlderReleaseMySqlFamily.TableCountSql(database, table);
    protected override string StampSql(string database) => $"SELECT Stamp FROM `{database}`.SchemaSmith_KindleStamp LIMIT 1";
    protected override void CreateLeastPrivilegeAccount(string password) => Exec(OlderReleaseMySqlFamily.CreateAccount(LeastPrivilegeLogin, password, Database));
    protected override string DropLeastPrivilegeAccountSql => $"DROP USER IF EXISTS '{LeastPrivilegeLogin}'@'%'";
    protected override IEnumerable<string> Statements(string script) => OlderReleaseMySqlFamily.Statements(script);
}
