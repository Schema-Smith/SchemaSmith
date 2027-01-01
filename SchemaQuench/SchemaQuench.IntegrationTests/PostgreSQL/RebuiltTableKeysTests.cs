// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class RebuiltTableKeysTests : RebuiltTableKeysSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "RebuiltTableKeysProduct";
    protected override string SchemaJson => "\"Schema\": \"public\", ";
    protected override string RelatedSchemaJson => "\"RelatedTableSchema\": \"public\", ";
    protected override string Int => "integer";
    // A constraint takes no order on PostgreSQL.
    protected override string ConstraintColumns => "tag";
    protected override string CaseSensitive => """{ "Name": "code", "DataType": "varchar(20)", "Nullable": false }""";
    protected override string CaseInsensitive => """{ "Name": "code", "DataType": "varchar(20)", "Nullable": false, "Collation": "\"public\".\"rbk_ci\"" }""";
    protected override string DropTables => $"DROP TABLE IF EXISTS public.{Table}; DROP TABLE IF EXISTS public.{Parent}; DROP TABLE IF EXISTS public.{Accepted}; " +
                                            "CREATE COLLATION IF NOT EXISTS public.rbk_ci (provider = icu, locale = 'und-u-ks-level2', deterministic = false)";

    protected override string TryEach(params (string Label, string Insert)[] rows) =>
        $"CREATE TABLE IF NOT EXISTS public.{Accepted} (label TEXT);\nDO $$ BEGIN\n" +
        string.Join("\n", rows.Select(r => $"BEGIN {r.Insert}; INSERT INTO {Accepted} VALUES ('{r.Label}'); EXCEPTION WHEN integrity_constraint_violation THEN NULL; END;")) + "\nEND $$;";

    protected override string Rules() => Scalar($"""
        SELECT COALESCE((SELECT STRING_AGG(c.relname || REGEXP_REPLACE(REGEXP_REPLACE(REPLACE(pg_get_indexdef(i.indexrelid), ', ', ','), '^.* USING btree ', ''), '[()]$', ')') || i.indisunique || i.indisvalid || COALESCE(c.reloptions::TEXT, ''), '; ' ORDER BY c.relname)
                           FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE i.indrelid = 'public.{Table}'::regclass), '') || ' | ' ||
               COALESCE((SELECT STRING_AGG(conname || ' ' || pg_get_constraintdef(oid), '; ' ORDER BY conname) FROM pg_constraint WHERE conrelid = 'public.{Table}'::regclass), '')
        """)?.ToString();

    // Rows that break it may be there, so it goes back unchecked.
    [Test]
    public void ACheckAndAForeignKeyThatWereNeverValidated_ComeBackSo()
    {
        FirstDeploy();
        Exec($"ALTER TABLE {Table} DROP CONSTRAINT ck_rbk_qty; ALTER TABLE {Table} DROP CONSTRAINT fk_rbk_parent; UPDATE {Table} SET qty = -5, parent_id = 77 WHERE id = 1; " +
             $"ALTER TABLE {Table} ADD CONSTRAINT ck_rbk_qty CHECK (qty > 0) NOT VALID; ALTER TABLE {Table} ADD CONSTRAINT fk_rbk_parent FOREIGN KEY (parent_id) REFERENCES {Parent} (id) NOT VALID");
        var before = Rules();
        Declare("bigint");

        var deploy = Deploy();

        Assert.That(Rules(), Is.EqualTo(before), string.Join("\n", deploy.Log));
    }

    [Test]
    public void ARowAnExclusionConstraintRefuses_IsRefused_WhileTheDeployStillRuns()
    {
        FirstDeploy();
        Exec($"ALTER TABLE {Table} ADD COLUMN during int4range; ALTER TABLE {Table} ADD CONSTRAINT ex_rbk EXCLUDE USING gist (during WITH &&) WHERE (id > 0) DEFERRABLE; UPDATE {Table} SET during = '[1,5)' WHERE id = 1");
        var before = Rules();
        WriteFile("Between", "rows.sql", TryEach(("exclusion", $"INSERT INTO {Table} (id, code, tag, during) VALUES (30, 'x', 30, '[2,3)')")));
        Declare("bigint");
        var table = System.IO.Path.Join(TemplateDir, "Tables", "table.json");
        System.IO.File.WriteAllText(table, System.IO.File.ReadAllText(table)
            .Replace("\"Indexes\":", """ "ExcludeConstraints": [ { "Name": "ex_rbk", "AccessMethod": "gist", "ExcludeColumns": [ { "Column": "during", "Operator": "&&" } ], "FilterExpression": "(id > 0)", "Deferrable": true } ], "Indexes":""")
            .Replace("\"Nullable\": true } ],\n", "\"Nullable\": true }, { \"Name\": \"during\", \"DataType\": \"int4range\", \"Nullable\": true } ],\n").Replace("\"Nullable\": true } ],\r\n", "\"Nullable\": true }, { \"Name\": \"during\", \"DataType\": \"int4range\", \"Nullable\": true } ],\r\n"));

        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(deploy.DescribeAudit(), Does.Contain("rebuilt"));
            Assert.That(Count($"SELECT COUNT(*) FROM {Accepted}"), Is.Zero, "the row that went in");
            Assert.That(Rules(), Is.EqualTo(before));
        });
    }
}
