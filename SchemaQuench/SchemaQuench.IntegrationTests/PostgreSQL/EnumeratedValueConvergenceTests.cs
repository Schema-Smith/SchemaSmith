// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class EnumeratedValueConvergenceTests : EnumeratedValueConvergenceSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";

    private static (string, string, string) Table(string name, string columns, string rest = "") => ("Tables", $"public.{name}.json", $$"""
        { "Schema": "public", "Name": "{{name}}", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }{{columns}} ],
          "Indexes": [ { "Name": "pk_{{name}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ]{{rest}} }
        """);

    private static string Drop(params string[] tables) => "DROP TABLE IF EXISTS " + string.Join(", ", tables.Select(t => "public." + t)) + " CASCADE";

    private int ServerVersion() => Convert.ToInt32(Scalar("SELECT current_setting('server_version_num')::int"));

    protected ConvergenceCase ForeignKeyCase() =>
        new("ForeignKey DeleteAction 'cascade', UpdateAction 'no action', MatchType 'full'",
            [Table("cc_fk_parent", ""),
             Table("cc_fk_child", """, { "Name": "parent_id", "DataType": "integer", "Nullable": true }""",
                 """, "ForeignKeys": [ { "Name": "cc_fk_child_parent", "Columns": "parent_id", "RelatedTableSchema": "public", "RelatedTable": "cc_fk_parent", "RelatedColumns": "id", "DeleteAction": "cascade", "UpdateAction": "no action", "MatchType": "full" } ]""")],
            [Drop("cc_fk_child", "cc_fk_parent")],
            Holds: "SELECT COUNT(*) FROM pg_constraint WHERE conname = 'cc_fk_child_parent' AND confdeltype = 'c' AND confupdtype = 'a' AND confmatchtype = 'f'");

    private static string Relation(string table, string condition) =>
        $"SELECT COUNT(*) FROM pg_class WHERE oid = 'public.{table}'::regclass AND {condition}";

    protected override IEnumerable<ConvergenceCase> Cases()
    {
        yield return ForeignKeyCase();
        yield return new("Column DataType 'BIT VARYING(8)', 'CHARACTER VARYING(10)', 'TIMESTAMP WITH TIME ZONE', 'DECIMAL(9,2)'; index key 'nulls first'",
            [("Tables", "public.cc_words.json", """
                { "Schema": "public", "Name": "cc_words",
                  "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false },
                               { "Name": "b", "DataType": "BIT VARYING(8)", "Nullable": true },
                               { "Name": "v", "DataType": "CHARACTER VARYING(10)", "Nullable": true },
                               { "Name": "t", "DataType": "TIMESTAMP WITH TIME ZONE", "Nullable": true },
                               { "Name": "d", "DataType": "DECIMAL(9,2)", "Nullable": true } ],
                  "Indexes": [ { "Name": "pk_cc_words", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                               { "Name": "ix_cc_words_v", "IndexColumns": "v nulls first" } ] }
                """)],
            [Drop("cc_words")],
            Holds: "SELECT CASE WHEN COUNT(*) = 4 THEN 1 ELSE 0 END FROM pg_attribute WHERE attrelid = 'public.cc_words'::regclass AND attnum > 0 AND "
                + "format_type(atttypid, atttypmod) IN ('bit varying(8)', 'character varying(10)', 'timestamp with time zone', 'numeric(9,2)')");
        yield return new("Column DataType 'int', 'integer', 'bigint' in lower and upper case",
            [Table("cc_ints", """, { "Name": "a", "DataType": "int", "Nullable": true }, { "Name": "b", "DataType": "integer", "Nullable": true }, { "Name": "c", "DataType": "bigint", "Nullable": true }, { "Name": "d", "DataType": "INTEGER", "Nullable": true }, { "Name": "e", "DataType": "BIGINT", "Nullable": true }, { "Name": "f", "DataType": "Int", "Nullable": true }""")],
            [Drop("cc_ints")],
            Holds: "SELECT CASE WHEN COUNT(*) = 6 THEN 1 ELSE 0 END FROM pg_attribute WHERE attrelid = 'public.cc_ints'::regclass AND attname IN ('a', 'b', 'c', 'd', 'e', 'f') AND atttypid = CASE WHEN attname IN ('c', 'e') THEN 'int8'::regtype ELSE 'int4'::regtype END");
        yield return new("Table PersistenceType 'unlogged', ReplicaIdentity 'full'",
            [Table("cc_tbl", "", """, "PersistenceType": "unlogged", "ReplicaIdentity": "full" """)],
            [Drop("cc_tbl")],
            Holds: Relation("cc_tbl", "relpersistence = 'u' AND relreplident = 'f'"));
        yield return new("Table ReplicaIdentity 'nothing'",
            [Table("cc_ri_n", "", """, "ReplicaIdentity": "nothing" """)],
            [Drop("cc_ri_n")],
            Holds: Relation("cc_ri_n", "relreplident = 'n'"));
        yield return new("Table ReplicaIdentity 'Index'",
            [Table("cc_ri_i", "", """, "ReplicaIdentity": "Index", "ReplicaIdentityIndex": "pk_cc_ri_i" """)],
            [Drop("cc_ri_i")],
            Holds: Relation("cc_ri_i", "relreplident = 'i'"));
        yield return new("Policy Permissive 'restrictive', Command 'select'",
            [Table("cc_pol", "", """, "RowLevelSecurity": true, "Policies": [ { "Name": "cc_pol_read", "Permissive": "restrictive", "Command": "select", "Roles": "PUBLIC", "UsingExpression": "id > 0" } ]""")],
            [Drop("cc_pol")],
            Holds: "SELECT COUNT(*) FROM pg_policies WHERE policyname = 'cc_pol_read' AND permissive = 'RESTRICTIVE' AND cmd = 'SELECT'");
        yield return new("Partitioning Method 'range'",
            [Table("cc_part", "", """, "Partitioning": { "Method": "range", "Expression": "id", "Partitions": [ { "Name": "cc_part_p1", "Bound": "FOR VALUES FROM (0) TO (100)" } ] }""")],
            [Drop("cc_part")],
            Holds: "SELECT COUNT(*) FROM pg_partitioned_table WHERE partrelid = 'public.cc_part'::regclass AND partstrat = 'r'");
        yield return new("Partitioning Method 'Hash'",
            [Table("cc_hpart", "", """, "Partitioning": { "Method": "Hash", "Expression": "id", "Partitions": [ { "Name": "cc_hpart_p0", "Bound": "FOR VALUES WITH (MODULUS 2, REMAINDER 0)" }, { "Name": "cc_hpart_p1", "Bound": "FOR VALUES WITH (MODULUS 2, REMAINDER 1)" } ] }""")],
            [Drop("cc_hpart")],
            Holds: "SELECT COUNT(*) FROM pg_partitioned_table WHERE partrelid = 'public.cc_hpart'::regclass AND partstrat = 'h'");
        yield return new("Sequence DataType 'INTEGER', PersistenceType 'unlogged'",
            [("Sequences", "public.cc_seq.json", """{ "Schema": "public", "Name": "cc_seq", "DataType": "INTEGER", "PersistenceType": "unlogged", "Start": 1, "Increment": 1 }""")],
            ["DROP SEQUENCE IF EXISTS public.cc_seq"],
            SkipReason: () => ServerVersion() < 150000 ? "an unlogged sequence needs PostgreSQL 15" : null,
            Holds: "SELECT COUNT(*) FROM pg_sequence s JOIN pg_class c ON c.oid = s.seqrelid WHERE c.relname = 'cc_seq' AND s.seqtypid = 'integer'::regtype AND c.relpersistence = 'u'");
    }
}
