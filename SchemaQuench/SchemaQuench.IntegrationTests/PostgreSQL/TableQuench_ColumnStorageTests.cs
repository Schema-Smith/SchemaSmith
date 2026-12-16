// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Parallelizable(scope: ParallelScope.Self)]
public class TableQuench_ColumnStorageTests : BaseTableQuenchTests
{
    // "Storage": "DEFAULT" names the column type's own strategy. The catalog reads back the strategy itself (EXTENDED for
    // text), so DEFAULT never compared equal: the column was modified on every deploy, with SET STORAGE DEFAULT, which
    // PostgreSQL accepts only from 16.
    [Test]
    public void StorageDefault_IsTheTypesOwnStrategy_SoARedeployIsANoOp_AndItRestoresTheStrategy()
    {
        var table = $"stor_{Guid.NewGuid():N}"[..16];
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        var json = $$"""
            [{ "Schema": "public", "Name": "{{table}}",
               "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false },
                            { "Name": "body", "DataType": "text", "Nullable": true, "Storage": "DEFAULT" } ] }]
            """;
        string Storage()
        {
            cmd.CommandText = $"SELECT a.attstorage::TEXT FROM pg_attribute a WHERE a.attrelid = 'public.{table}'::regclass AND a.attname = 'body'";
            return cmd.ExecuteScalar()?.ToString() ?? "";
        }
        int Modified()
        {
            cmd.CommandText = $"""SELECT COUNT(*) FROM "SchemaSmith"."ChangeAudit" WHERE "SessionId" = pg_backend_pid() AND "ObjectName" LIKE '%{table}.body' AND "ActionType" = 'modified'""";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
        void Deploy()
        {
            cmd.CommandText = """DELETE FROM "SchemaSmith"."ChangeAudit" WHERE "SessionId" = pg_backend_pid()""";
            cmd.ExecuteNonQuery();
            RunTableQuenchProc(cmd, json);
        }
        try
        {
            Deploy();
            Assert.That(Storage(), Is.EqualTo("x"), "created with text's own strategy, EXTENDED");

            Deploy();
            Assert.That(Modified(), Is.Zero, "a redeploy changes nothing");

            cmd.CommandText = $"ALTER TABLE public.{table} ALTER COLUMN body SET STORAGE MAIN";
            cmd.ExecuteNonQuery();
            Deploy();
            Assert.Multiple(() =>
            {
                Assert.That(Storage(), Is.EqualTo("x"), "a strategy changed by hand goes back to the type's own");
                Assert.That(Modified(), Is.EqualTo(1));
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS public.{table}";
            cmd.ExecuteNonQuery();
        }
    }
}
