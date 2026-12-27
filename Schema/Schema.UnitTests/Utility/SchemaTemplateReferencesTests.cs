// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NUnit.Framework;
using Schema.Domain;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

/// <summary>
/// A table read from one tenant schema comes back in the schema template's form: every reference to that schema is the
/// quoted token, every other reference is as written, and a reference that names no schema is reported with where it is.
/// </summary>
[TestFixture]
public class SchemaTemplateReferencesTests
{
    private static Table Table(Platform platform, string json) => PlatformDeserializer.DeserializeTable(json, platform);
    private static string Json(object value) => JsonConvert.SerializeObject(value);

    private const string SqlServerTenantTable = """
        {
          "Schema": "[Acme]", "Name": "Orders",
          "Columns": [
            { "Name": "Phone", "DataType": "[ACME].[Phone]" },
            { "Name": "Total", "DataType": "INT", "ComputedExpression": "acme.fn_total([Id]) + dbo.fn_tax([Id])" },
            { "Name": "Note", "DataType": "NVARCHAR(50)", "Default": "('acme.not_a_name')" },
            { "Name": "Code", "DataType": "INT", "CheckExpression": "@acme.value = 1 OR #acme.c = 1 OR [acme.x] = 1" }
          ],
          "CheckConstraints": [ { "Name": "CK_Region", "Expression": "[Acme].[fn_ok]([Region]) = 1" } ],
          "ForeignKeys": [
            { "Name": "FK_Own", "Columns": "[CustomerId]", "RelatedTableSchema": "[acme]", "RelatedTable": "Customers", "RelatedColumns": "[Id]" },
            { "Name": "FK_Shared", "Columns": "[RegionId]", "RelatedTableSchema": "dbo", "RelatedTable": "Regions", "RelatedColumns": "[Id]" }
          ],
          "Indexes": [ { "Name": "IX_Open", "IndexColumns": "[Id]", "FilterExpression": "[Status] = 1" } ]
        }
        """;

    [Test]
    public void OnSqlServer_TheTableIsRewrittenInPlace_InAnyCase_AndItsSchemaIsCleared()
    {
        var table = (SqlServerTable)Table(Platform.SqlServer, SqlServerTenantTable);
        var columns = table.Columns.Cast<SqlServerColumn>().ToList();

        var found = SchemaTemplateReferences.Tokenize(table, Platform.SqlServer, "acme");

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.Empty);
            Assert.That(table.Schema, Is.Null, "the deploy fills the table's own schema with the token");
            Assert.That(columns[0].DataType, Is.EqualTo("[{{SchemaName}}].[Phone]"));
            Assert.That(columns[1].ComputedExpression, Is.EqualTo("[{{SchemaName}}].fn_total([Id]) + dbo.fn_tax([Id])"));
            Assert.That(columns[2].Default, Is.EqualTo("('acme.not_a_name')"), "a string literal is never changed");
            Assert.That(columns[3].CheckExpression, Is.EqualTo("@acme.value = 1 OR #acme.c = 1 OR [acme.x] = 1"),
                "a variable, a temporary table and one delimited name are not the schema");
            Assert.That(table.CheckConstraints[0].Expression, Is.EqualTo("[{{SchemaName}}].[fn_ok]([Region]) = 1"));
            Assert.That(((SqlServerForeignKey)table.ForeignKeys[0]).RelatedTableSchema, Is.Null);
            Assert.That(((SqlServerForeignKey)table.ForeignKeys[1]).RelatedTableSchema, Is.EqualTo("dbo"));
        });
    }

    [Test]
    public void AReferenceNamingNoSchema_IsReportedWithItsPath()
    {
        var table = Table(Platform.SqlServer, """
            { "Schema": "acme", "Name": "T",
              "Columns": [ { "Name": "Total", "DataType": "INT", "ComputedExpression": "(SELECT 1\r\nFROM Orders)" } ],
              "CheckConstraints": [ { "Name": "CK_x", "Expression": "acme.f(1) = 1" } ] }
            """);

        var found = SchemaTemplateReferences.Tokenize(table, Platform.SqlServer, "acme");

        Assert.That(found, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(found[0].Path, Is.EqualTo("Columns[Total].ComputedExpression"));
            Assert.That(found[0].Label, Is.EqualTo("Column.ComputedExpression 'Total'"));
            Assert.That(found[0].Lines, Is.EqualTo(new[] { "FROM Orders)" }));
            Assert.That(found[0].Lines, Is.Not.InstanceOf<System.Collections.Generic.List<string>>(), "the report cannot be changed through a cast");
            Assert.That(((SqlServerColumn)table.Columns[0]).ComputedExpression, Is.EqualTo("(SELECT 1\r\nFROM Orders)"),
                "a name with no schema is left as written, never qualified with the token");
        });
    }

    [TestCase(Platform.SqlServer, "acme")]
    [TestCase(Platform.SqlServer, "[acme]")]
    [TestCase(Platform.PostgreSQL, "acme")]
    [TestCase(Platform.PostgreSQL, "\"acme\"")]
    public void OneExpressionAlone_IsRewrittenAsTheWholeTableRewritesIt(Platform platform, string sourceSchema)
    {
        var json = platform == Platform.SqlServer ? SqlServerTenantTable : """
            { "Schema": "acme", "Name": "orders",
              "Columns": [ { "Name": "total", "DataType": "acme.money_t", "Default": "ACME.next_total()",
                             "GenerationExpression": "\"acme\".f(a) + \"Acme\".g(a)", "CheckExpression": "acme.ok(a)" } ],
              "CheckConstraints": [ { "Name": "ck", "Expression": "acme.ok(a) AND public.ok(a)" } ],
              "Indexes": [ { "Name": "ix", "IndexColumns": "acme.norm(code)", "FilterExpression": "acme.live(a)" } ],
              "Policies": [ { "Name": "p", "UsingExpression": "acme.mine(a)", "WithCheckExpression": "acme.mine(a)" } ] }
            """;
        static string[] Expressions(Table t) => t switch
        {
            SqlServerTable ss => ss.Columns.Cast<SqlServerColumn>()
                .SelectMany(c => new[] { c.DataType, c.Default, c.ComputedExpression, c.CheckExpression })
                .Concat(ss.CheckConstraints.Select(c => c.Expression))
                .Concat(ss.Indexes.Cast<SqlServerIndex>().Select(i => i.FilterExpression)).ToArray(),
            PostgreSqlTable pg => pg.Columns.Cast<PostgreSqlColumn>()
                .SelectMany(c => new[] { c.DataType, c.Default, c.GenerationExpression, c.CheckExpression })
                .Concat(pg.CheckConstraints.Select(c => c.Expression))
                .Concat(pg.Indexes.Cast<PostgreSqlIndex>().SelectMany(i => new[] { i.IndexColumns, i.FilterExpression }))
                .Concat(pg.Policies.SelectMany(p => new[] { p.UsingExpression, p.WithCheckExpression })).ToArray(),
            _ => []
        };
        var table = Table(platform, json);
        var originals = Expressions(table);

        SchemaTemplateReferences.Tokenize(table, platform, sourceSchema);

        var alone = originals.Select(e => e == null ? null : SchemaTemplateReferences.Tokenize(e, platform, sourceSchema).Body);
        Assert.That(Expressions(table), Is.EqualTo(alone));
        Assert.That(Expressions(table), Has.Some.Contains("{{SchemaName}}"), "the case rewrites something");
    }

    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    public void ATableThatAlreadyHoldsTheToken_QuotedOrBare_ComesBackUnchanged(Platform platform)
    {
        var token = platform == Platform.SqlServer ? "[{{SchemaName}}]" : "\"{{SchemaName}}\"";
        var json = $$$"""
            { "Name": "T",
              "Columns": [ { "Name": "A", "DataType": "INT", "Default": "{{SchemaName}}.next_a()" } ],
              "CheckConstraints": [ { "Name": "CK_a", "Expression": "{{{token.Replace("\"", "\\\"")}}}.ok(A) = 1" } ] }
            """;
        var table = Table(platform, json);
        var before = Json(table);

        SchemaTemplateReferences.Tokenize(table, platform, "acme");
        Assert.That(Json(table), Is.EqualTo(before), "a tokenized table is left as it is");

        var once = Table(platform, platform == Platform.SqlServer ? SqlServerTenantTable : """
            { "Schema": "acme", "Name": "t",
              "Columns": [ { "Name": "a", "DataType": "acme.money_t", "GenerationExpression": "ACME.f(a) + \"acme\".g(a)" } ],
              "CheckConstraints": [ { "Name": "ck", "Expression": "acme.ok(a) AND public.ok(a)" } ] }
            """);
        SchemaTemplateReferences.Tokenize(once, platform, "acme");
        var afterOnce = Json(once);
        SchemaTemplateReferences.Tokenize(once, platform, "acme");
        Assert.That(Json(once), Is.EqualTo(afterOnce), "rewriting twice is rewriting once");
    }

    // PostgreSQL folds an unquoted name to lowercase, so acme is reached in any case unquoted and only as spelled quoted.
    [Test]
    public void OnPostgreSql_ALowercaseSource_IsReachedUnquotedInAnyCase_AndQuotedOnlyAsSpelled()
    {
        var table = (PostgreSqlTable)Table(Platform.PostgreSQL, """
            { "Schema": "acme", "Name": "orders",
              "Columns": [ { "Name": "total", "DataType": "acme.money_t", "GenerationExpression": "ACME.f(a) + \"acme\".g(a) + \"Acme\".h(a) + ARRAY[acme.k()][1]" } ],
              "ForeignKeys": [ { "Name": "fk", "Columns": "a", "RelatedTableSchema": "\"acme\"", "RelatedTable": "c", "RelatedColumns": "id" } ] }
            """);

        var found = SchemaTemplateReferences.Tokenize(table, Platform.PostgreSQL, "acme");

        var col = (PostgreSqlColumn)table.Columns[0];
        Assert.Multiple(() =>
        {
            Assert.That(found, Is.Empty);
            Assert.That(table.Schema, Is.Null);
            Assert.That(col.DataType, Is.EqualTo("\"{{SchemaName}}\".money_t"));
            Assert.That(col.GenerationExpression,
                Is.EqualTo("\"{{SchemaName}}\".f(a) + \"{{SchemaName}}\".g(a) + \"Acme\".h(a) + ARRAY[\"{{SchemaName}}\".k()][1]"));
            Assert.That(((PostgreSqlForeignKey)table.ForeignKeys[0]).RelatedTableSchema, Is.Null);
        });
    }

    // #978: in a SQL Server database that keeps case apart, Acme is another schema.
    [TestCase(false, "[{{SchemaName}}].f(a) + [{{SchemaName}}].g(a)")]
    [TestCase(true, "[{{SchemaName}}].f(a) + [Acme].g(a)")]
    public void OnSqlServer_ANameInAnotherCase_IsTheSource_UnlessTheDatabaseKeepsCaseApart(bool keepsCaseApart, string expected)
    {
        var references = new SchemaTemplateReferences(Platform.SqlServer, "acme", keepsCaseApart);

        Assert.Multiple(() =>
        {
            Assert.That(references.RewriteBody("[acme].f(a) + [Acme].g(a)").Body, Is.EqualTo(expected));
            Assert.That(references.IsSourceSchema("[Acme]"), Is.EqualTo(!keepsCaseApart));
            Assert.That(references.IsSourceSchema("[acme]"), Is.True);
        });
    }

    [Test]
    public void OnPostgreSql_AMixedCaseSource_IsReachedOnlyQuoted()
    {
        var table = Table(Platform.PostgreSQL, """
            { "Schema": "TenantA", "Name": "t",
              "CheckConstraints": [ { "Name": "ck", "Expression": "\"TenantA\".ok(a) AND TenantA.ok(a) AND tenanta.ok(a)" } ] }
            """);

        SchemaTemplateReferences.Tokenize(table, Platform.PostgreSQL, "\"TenantA\"");

        Assert.That(table.CheckConstraints[0].Expression, Is.EqualTo("\"{{SchemaName}}\".ok(a) AND TenantA.ok(a) AND tenanta.ok(a)"),
            "unquoted, TenantA folds to tenanta, which is another schema");
    }

    // PostgreSQL prints an IN list of strings as = ANY (ARRAY['a'::text, ...]); [ there opens an array, not a name.
    [Test]
    public void OnPostgreSql_AStringInsideAnArray_IsNeverChanged()
    {
        const string expression = "(domain = ANY (ARRAY['acme.com'::text, 'ops@acme.com'::text, E'it\\'s acme.x'::text])) AND acme.ok(domain)";

        var result = SchemaTemplateReferences.Tokenize(expression, Platform.PostgreSQL, "acme");

        Assert.That(result.Body, Is.EqualTo(
            "(domain = ANY (ARRAY['acme.com'::text, 'ops@acme.com'::text, E'it\\'s acme.x'::text])) AND \"{{SchemaName}}\".ok(domain)"));
    }

    // PostgreSQL lowercases only A-Z in an unquoted name, so Élan is reached unquoted as ÉLAN and never as élan.
    [TestCase("Élan", "ÉLAN.f(a) + élan.g(a)", "\"{{SchemaName}}\".f(a) + élan.g(a)")]
    [TestCase("élan", "Élan.f(a) + élan.g(a)", "Élan.f(a) + \"{{SchemaName}}\".g(a)")]
    public void OnPostgreSql_OnlyAsciiLettersFold(string source, string expression, string expected)
    {
        Assert.That(SchemaTemplateReferences.Tokenize(expression, Platform.PostgreSQL, source).Body, Is.EqualTo(expected));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    public void ABlankSourceSchema_ChangesNothing(string source)
    {
        var table = Table(Platform.SqlServer, SqlServerTenantTable);
        var before = Json(table);

        Assert.That(SchemaTemplateReferences.Tokenize(table, Platform.SqlServer, source), Is.Empty);
        Assert.That(Json(table), Is.EqualTo(before));
    }

    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void OnMySqlAndMariaDb_TheTableIsUnchanged(Platform platform)
    {
        var table = Table(platform, """
            { "Name": "orders", "Columns": [ { "Name": "a", "DataType": "INT", "Default": "(shop.f())" } ],
              "CheckConstraints": [ { "Name": "ck", "Expression": "shop.ok(a)" } ] }
            """);
        var before = Json(table);

        var found = SchemaTemplateReferences.Tokenize(table, platform, "shop");

        Assert.That(found, Is.Empty);
        Assert.That(Json(table), Is.EqualTo(before));
    }

    [Test]
    public void OneInstance_IsSafeToShareAcrossThreads()
    {
        var shared = new SchemaTemplateReferences(Platform.SqlServer, "acme");
        var expected = Table(Platform.SqlServer, SqlServerTenantTable);
        shared.Rewrite(expected);

        var results = new string[64];
        Parallel.For(0, results.Length, i =>
        {
            var table = Table(Platform.SqlServer, SqlServerTenantTable);
            shared.Rewrite(table);
            results[i] = Json(table);
        });

        Assert.That(results, Is.All.EqualTo(Json(expected)));
    }
}
