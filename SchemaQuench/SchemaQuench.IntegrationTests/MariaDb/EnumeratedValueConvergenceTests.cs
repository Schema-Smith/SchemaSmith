// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class EnumeratedValueConvergenceTests : EnumeratedValueConvergenceSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";

    private static (string, string, string) Table(string name, string columns, string rest = "", string indexes = "") => ("Tables", $"{name}.json", $$"""
        { "Name": "`{{name}}`", "Engine": "InnoDB", "Columns": [ { "Name": "`id`", "DataType": "INT", "Nullable": false }{{columns}} ],
          "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "`id`" }{{indexes}} ]{{rest}} }
        """);

    private string Drop(params string[] tables) => "DROP TABLE IF EXISTS " + string.Join(", ", tables.Select(t => $"`{MainDb}`.`{t}`"));

    private Version ServerVersion() => Version.Parse(Regex.Match(Convert.ToString(Scalar("SELECT VERSION()")) ?? "", @"^\d+\.\d+").Value);

    protected override IEnumerable<ConvergenceCase> Cases()
    {
        yield return new("Column DataType 'int', 'integer', 'bigint' in lower and upper case",
            [Table("cc_ints", """, { "Name": "`a`", "DataType": "int", "Nullable": true }, { "Name": "`b`", "DataType": "integer", "Nullable": true }, { "Name": "`c`", "DataType": "bigint", "Nullable": true }, { "Name": "`d`", "DataType": "INTEGER", "Nullable": true }, { "Name": "`e`", "DataType": "BIGINT", "Nullable": true }, { "Name": "`f`", "DataType": "Int", "Nullable": true }""")],
            [Drop("cc_ints")],
            Holds: $"SELECT CASE WHEN COUNT(*) = 6 THEN 1 ELSE 0 END FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'cc_ints' AND COLUMN_NAME IN ('a', 'b', 'c', 'd', 'e', 'f') AND DATA_TYPE = CASE WHEN COLUMN_NAME IN ('c', 'e') THEN 'bigint' ELSE 'int' END");
        yield return new("ForeignKey DeleteAction 'cascade', UpdateAction 'no action'",
            [Table("cc_fk_parent", ""),
             Table("cc_fk_child", """, { "Name": "`parent_id`", "DataType": "INT", "Nullable": true }""",
                 """, "ForeignKeys": [ { "Name": "cc_fk_child_parent", "Columns": "`parent_id`", "RelatedTable": "`cc_fk_parent`", "RelatedColumns": "`id`", "DeleteAction": "cascade", "UpdateAction": "no action" } ]""")],
            [Drop("cc_fk_child", "cc_fk_parent")]);
        yield return new("Column Generated 'virtual', Index IndexType 'btree', Table RowFormat 'dynamic'",
            [Table("cc_tbl", """, { "Name": "`twice`", "DataType": "INT", "Nullable": true, "Generated": "virtual", "GenerationExpression": "`id` * 2" }""",
                """, "RowFormat": "dynamic" """, """, { "Name": "ix_cc_tbl_twice", "IndexColumns": "`twice`", "IndexType": "btree" }""")],
            [Drop("cc_tbl")]);
        yield return new("Column GeneratedAlways 'rowstart' and 'ROWEND'",
            [Table("cc_sv", """
                , { "Name": "`rs`", "DataType": "TIMESTAMP(6)", "Nullable": false, "GeneratedAlways": "rowstart" }
                , { "Name": "`re`", "DataType": "TIMESTAMP(6)", "Nullable": false, "GeneratedAlways": "ROWEND", "Invisible": true }
                """, """, "IsSystemVersioned": true """)],
            [Drop("cc_sv")],
            SkipReason: () => ServerVersion() < new Version(10, 3) ? "a system-versioned table needs MariaDB 10.3" : null);
        yield return new("Partitioning Method 'range', Subpartitioning Method 'hash'",
            [("Tables", "cc_part.json", """
                { "Name": "`cc_part`", "Engine": "InnoDB",
                  "Columns": [ { "Name": "`id`", "DataType": "INT", "Nullable": false }, { "Name": "`yr`", "DataType": "INT", "Nullable": false } ],
                  "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "`id`,`yr`" } ],
                  "Partitioning": { "Method": "range", "Expression": "yr", "Subpartitioning": { "Method": "hash", "Expression": "id", "Count": 2 },
                                    "Partitions": [ { "Name": "p0", "Values": "2000" }, { "Name": "pmax", "Values": "MAXVALUE" } ] } }
                """)],
            [Drop("cc_part")]);
        yield return new("Event ScheduleType 'every', Status 'disable'",
            [("Events", "cc_evt.json", """{ "Name": "cc_evt", "ScheduleType": "every", "Interval": "1 DAY", "Starts": "2030-01-01 00:00:00", "Status": "disable", "Definition": "SET @cc_evt = 1" }""")],
            [$"DROP EVENT IF EXISTS `{MainDb}`.`cc_evt`"]);
        yield return new("Sequence DataType 'SMALLINT UNSIGNED'",
            [("Sequences", "cc_seq.json", """{ "Name": "cc_seq", "DataType": "SMALLINT UNSIGNED", "Start": 1, "Increment": 1, "MinValue": 1, "MaxValue": 1000 }""")],
            [$"DROP SEQUENCE IF EXISTS `{MainDb}`.`cc_seq`"],
            SkipReason: () => ServerVersion() < new Version(11, 5) ? "a sequence type other than bigint needs MariaDB 11.5" : null);
        yield return new("Sequence DataType 'BIGINT'",
            [("Sequences", "cc_seq_big.json", """{ "Name": "cc_seq_big", "DataType": "BIGINT", "Start": 1, "Increment": 1 }""")],
            [$"DROP SEQUENCE IF EXISTS `{MainDb}`.`cc_seq_big`"],
            SkipReason: () => ServerVersion() < new Version(10, 3) ? "a sequence needs MariaDB 10.3" : null);
        yield return new("Index Distance 'COSINE'",
            [Table("cc_vec", """, { "Name": "`v`", "DataType": "VECTOR(3)", "Nullable": false }""", "",
                """, { "Name": "ix_cc_vec", "IndexColumns": "`v`", "IndexType": "vector", "M": 8, "Distance": "COSINE" }""")],
            [Drop("cc_vec")],
            SkipReason: () => ServerVersion() < new Version(11, 7) ? "a vector index's distance needs MariaDB 11.7" : null);
    }
}
