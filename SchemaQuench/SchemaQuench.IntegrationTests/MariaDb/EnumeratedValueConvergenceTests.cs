// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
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

    private static (string, string, string) Table(string name, string columns, string rest = "") => ("Tables", $"{name}.json", $$"""
        { "Name": "`{{name}}`", "Engine": "InnoDB", "Columns": [ { "Name": "`id`", "DataType": "INT", "Nullable": false }{{columns}} ],
          "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "`id`" } ]{{rest}} }
        """);

    private string Drop(params string[] tables) => "DROP TABLE IF EXISTS " + string.Join(", ", tables.Select(t => $"`{MainDb}`.`{t}`"));

    protected override IEnumerable<ConvergenceCase> Cases()
    {
        yield return new("ForeignKey DeleteAction 'cascade', UpdateAction 'no action'",
            [Table("cc_fk_parent", ""),
             Table("cc_fk_child", """, { "Name": "`parent_id`", "DataType": "INT", "Nullable": true }""",
                 """, "ForeignKeys": [ { "Name": "cc_fk_child_parent", "Columns": "`parent_id`", "RelatedTable": "`cc_fk_parent`", "RelatedColumns": "`id`", "DeleteAction": "cascade", "UpdateAction": "no action" } ]""")],
            [Drop("cc_fk_child", "cc_fk_parent")]);
    }
}
