// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// Names PostgreSQL stores otherwise than a package writes them, and names that only start like a type's: a redeploy of an
/// unchanged table leaves it as it is.
/// </summary>
[Category("PostgreSQL")]
[Parallelizable(scope: ParallelScope.Self)]
public class TableQuench_NameAsStoredTests : BaseTableQuenchTests
{
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];

    private static string Text(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    private void With(string cleanup, Action<IDbCommand> body)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try { body(cmd); }
        finally { Text(cmd, cleanup); }
    }

    // The server cuts the generated name CK_<table>_<column> at 63 bytes.
    [Test]
    public void AColumnCheckWhoseNameIsTooLong_IsKept_Changed_AndRemoved()
    {
        var table = $"long_{_id}_{new string('t', 30)}";
        var column = new string('c', 40);
        string Json(string check) => $$"""
            [{ "Schema": "public", "Name": "{{table}}", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false },
               { "Name": "{{column}}", "DataType": "integer", "Nullable": true{{(check == null ? "" : $", \"CheckExpression\": \"\\\"{column}\\\" > {check}\"")}} } ] }]
            """;
        var checks = $"SELECT STRING_AGG(oid || ' ' || conname || ' ' || pg_get_constraintdef(oid), '; ') FROM pg_constraint WHERE conrelid = 'public.\"{table}\"'::regclass AND contype = 'c'";
        With($"DROP TABLE IF EXISTS public.\"{table}\"", cmd =>
        {
            RunTableQuenchProc(cmd, Json("0"));
            var first = Text(cmd, checks);
            Assert.That(first, Does.Contain("> 0"), "the check is there");

            RunTableQuenchProc(cmd, Json("0"));
            Assert.That(Text(cmd, checks), Is.EqualTo(first), "an unchanged check is left alone");

            RunTableQuenchProc(cmd, Json("5"));
            Assert.That(Text(cmd, checks), Does.Contain("> 5").And.Not.Contain("> 0"), "a changed one is replaced");

            RunTableQuenchProc(cmd, Json(null));
            Assert.That(Text(cmd, checks), Is.Empty, "one no longer declared is removed");
        });
    }

    // The catalog spells an access method in lowercase; CREATE INDEX takes any case.
    [Test]
    public void AnAccessMethodInAnotherCase_IsTheSameOne()
    {
        var table = $"am_{_id}";
        var json = $$"""
            [{ "Schema": "public", "Name": "{{table}}", "AccessMethod": "HEAP", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "r", "DataType": "int4range", "Nullable": true } ],
               "Indexes": [ { "Name": "ix_{{table}}", "IndexColumns": "id", "AccessMethod": "BTREE" }, { "Name": "ixg_{{table}}", "IndexColumns": "r", "AccessMethod": "GiST" } ],
               "ExcludeConstraints": [ { "Name": "ex_{{table}}", "AccessMethod": "GIST", "ExcludeColumns": [ { "Column": "r", "Operator": "&&" } ] } ] }]
            """;
        var relations = $"SELECT STRING_AGG(indexrelid::regclass || ' ' || indexrelid, '; ' ORDER BY indexrelid) || ' ' || 'public.{table}'::regclass::oid FROM pg_index WHERE indrelid = 'public.{table}'::regclass";
        With($"DROP TABLE IF EXISTS public.{table}", cmd =>
        {
            RunTableQuenchProc(cmd, json);
            var first = Text(cmd, relations);
            Assert.That(first, Does.Contain("ix_").And.Contain("ixg_").And.Contain("ex_"));

            RunTableQuenchProc(cmd, json);
            Assert.That(Text(cmd, relations), Is.EqualTo(first), "nothing is built again");
        });
    }

    // A type of the user's whose name, or whose schema's name, starts like a built-in type's.
    [TestCase("character_{0}.kind", "character_{0}")]
    [TestCase("characters_{0}.kind", "characters_{0}")]
    [TestCase("decimal_{0}.kind", "decimal_{0}")]
    [TestCase("bpchar_{0}.kind", "bpchar_{0}")]
    public void ATypeWhoseNameStartsLikeABuiltInOnes_IsUsedAsDeclared(string type, string schema)
    {
        var (declared, inSchema, table) = (string.Format(type, _id), string.Format(schema, _id), $"ty_{schema[..4]}{schema.Length}_{_id}");
        var json = $$"""[{ "Schema": "public", "Name": "{{table}}", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "k", "DataType": "{{declared}}", "Nullable": true } ] }]""";
        With($"DROP TABLE IF EXISTS public.{table}; DROP SCHEMA IF EXISTS {inSchema} CASCADE", cmd =>
        {
            Text(cmd, $"CREATE SCHEMA {inSchema}; CREATE TYPE {declared} AS ENUM ('a', 'b')");
            RunTableQuenchProc(cmd, json);
            RunTableQuenchProc(cmd, json);
            Assert.That(Text(cmd, $"SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'public.{table}'::regclass AND attname = 'k'"), Is.EqualTo(declared));
        });
    }
}
