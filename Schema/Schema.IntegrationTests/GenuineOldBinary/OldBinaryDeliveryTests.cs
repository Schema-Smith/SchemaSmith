// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.GenuineOldBinary;

// The XML delivery script on a genuine old binary. Before SQL Server 2016 a COLLATE cannot be applied to an expression that
// holds another, which no newer server reports, whatever the database's compatibility level.
[Explicit("Requires a genuine pre-2017 SQL Server instance; run manually via the SmithySettings_SqlServer__* env vars.")]
[TestFixture]
public class OldBinaryDeliveryTests
{
    [Test]
    public void TextIsStoredInItsColumnsCodePage_AndACharacterItLacksIsRefused()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        IDbConnection Open(string database)
        {
            var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"] ?? "127.0.0.1", database,
                config["SqlServer:User"], config["SqlServer:Password"], config["SqlServer:Port"], ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties")));
            conn.Open();
            return conn;
        }
        var db = $"OldBinDelivery_{Guid.NewGuid():N}"[..28];
        using var master = Open("master");
        Scalar(master, $"CREATE DATABASE [{db}]");
        try
        {
            using var conn = Open(db);
            Scalar(conn, "CREATE TABLE dbo.T ([Code] VARCHAR(20) COLLATE Cyrillic_General_CI_AS NOT NULL PRIMARY KEY, [Plain] VARCHAR(20) NULL)");
            void Deliver(string code, string plain, bool update)
            {
                using var cmd = conn.CreateCommand();
                Scalar(conn, MergeScriptHelper.BuildMergeScript(Platform.SqlServer, cmd, "dbo", "T",
                    $"<rows><row><c n=\"Code\">{code}</c><c n=\"Plain\">{plain}</c></row></rows>", "[Code]", mergeUpdate: update, mergeDelete: false,
                    disableTriggers: false, tokenizeScripts: false, mergeFilter: null, contentEncoding: "Xml"));
            }

            Deliver("При", "café", update: true);
            Assert.That(Scalar(conn, "SELECT COUNT(*) FROM dbo.T WHERE CAST([Code] AS VARBINARY(20)) = 0xCFF0E8 AND CAST([Plain] AS VARBINARY(20)) = 0x636166E9"), Is.EqualTo("1"));

            foreach (var update in new[] { true, false })
                Assert.That(() => Deliver("Да", "Да", update), Throws.InstanceOf<System.Data.Common.DbException>().With.Message.Contains("code page"), $"update: {update}");
            Assert.That(Scalar(conn, "SELECT COUNT(*) FROM dbo.T"), Is.EqualTo("1"));
        }
        finally
        {
            Scalar(master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]");
        }
    }

    private static string Scalar(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString();
    }
}
