// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
// The suite database takes a case-sensitive collation (ForeignCollation), so a value compared exactly under the
// database collation fails here as it would for a user with a case-sensitive database.
[NonParallelizable]
public class EnumeratedValueConvergenceTests : EnumeratedValueConvergenceSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";

    private static (string, string, string) Table(string name, string columns, string rest = "") => ("Tables", $"dbo.{name}.json", $$"""
        { "Schema": "[dbo]", "Name": "[{{name}}]", "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }{{columns}} ],
          "Indexes": [ { "Name": "[pk_{{name}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ]{{rest}} }
        """);

    private static string Drop(params string[] tables) => "DROP TABLE IF EXISTS " + string.Join(", ", tables.Select(t => "[dbo].[" + t + "]"));

    protected override IEnumerable<ConvergenceCase> Cases()
    {
        yield return new("ForeignKey DeleteAction 'cascade', UpdateAction 'no action'",
            [Table("cc_fk_parent", ""),
             Table("cc_fk_child", """, { "Name": "[parent_id]", "DataType": "INT", "Nullable": true }""",
                 """, "ForeignKeys": [ { "Name": "[cc_fk_child_parent]", "Columns": "[parent_id]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[cc_fk_parent]", "RelatedColumns": "[id]", "DeleteAction": "cascade", "UpdateAction": "no action" } ]""")],
            [Drop("cc_fk_child", "cc_fk_parent")]);
    }
}
