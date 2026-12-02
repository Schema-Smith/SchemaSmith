// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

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

    protected override IEnumerable<ConvergenceCase> Cases()
    {
        yield return new("ForeignKey DeleteAction 'cascade', UpdateAction 'no action'",
            [Table("cc_fk_parent", ""),
             Table("cc_fk_child", """, { "Name": "parent_id", "DataType": "integer", "Nullable": true }""",
                 """, "ForeignKeys": [ { "Name": "cc_fk_child_parent", "Columns": "parent_id", "RelatedTableSchema": "public", "RelatedTable": "cc_fk_parent", "RelatedColumns": "id", "DeleteAction": "cascade", "UpdateAction": "no action" } ]""")],
            [Drop("cc_fk_child", "cc_fk_parent")]);
    }
}
