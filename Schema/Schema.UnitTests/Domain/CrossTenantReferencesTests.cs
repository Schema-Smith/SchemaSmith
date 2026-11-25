// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;

namespace Schema.UnitTests.Domain;

/// <summary>
/// A schema template's declaration that names one of the template's own tenants outright -- a foreign key's
/// RelatedTableSchema, a schema-qualified DataType -- makes every other tenant's copy reach into that tenant. These pin
/// which references count, how names compare on each engine, and what the warning tells the user to do.
/// </summary>
[TestFixture]
public class CrossTenantReferencesTests
{
    private const string Identification = "SELECT name FROM tenants";

    private static Template SqlServerTemplate(params SqlServerTable[] tables)
    {
        var template = new Template
        {
            Name = "TenantBody",
            SchemaIdentificationScript = Identification,
            Product = new Product { Platform = Platform.SqlServer }
        };
        template.Tables.AddRange(tables);
        return template;
    }

    private static Template PostgreSqlTemplate(params PostgreSqlTable[] tables)
    {
        var template = new Template
        {
            Name = "TenantBody",
            SchemaIdentificationScript = Identification,
            Product = new Product { Platform = Platform.PostgreSQL }
        };
        template.Tables.AddRange(tables);
        return template;
    }

    private static SqlServerTable Orders(string relatedSchema = null, string phoneType = "varchar(20)") => new()
    {
        Name = "Orders",
        Schema = SchemaDefaultResolver.SchemaNameToken,
        Columns = { new SqlServerColumn { Name = "CustomerId", DataType = "int" }, new SqlServerColumn { Name = "Phone", DataType = phoneType } },
        ForeignKeys =
        {
            new SqlServerForeignKey
            {
                Name = "FK_Orders_Customers", Columns = "CustomerId", RelatedTable = "Customers", RelatedColumns = "Id",
                RelatedTableSchema = relatedSchema ?? SchemaDefaultResolver.SchemaNameToken
            }
        }
    };

    private static PostgreSqlTable PgOrders(string relatedSchema = null, string tierType = "text") => new()
    {
        Name = "orders",
        Schema = SchemaDefaultResolver.SchemaNameToken,
        Columns = { new PostgreSqlColumn { Name = "customer_id", DataType = "integer" }, new PostgreSqlColumn { Name = "tier", DataType = tierType } },
        ForeignKeys =
        {
            new PostgreSqlForeignKey
            {
                Name = "fk_orders_customers", Columns = "customer_id", RelatedTable = "customers", RelatedColumns = "id",
                RelatedTableSchema = relatedSchema ?? SchemaDefaultResolver.SchemaNameToken
            }
        }
    };

    private static List<string> Warnings(Template template, params string[] tenants) =>
        CrossTenantReferences.Warnings(template, tenants).ToList();

    // ---- Warnings at deploy ----

    [Test]
    public void ForeignKey_IntoAnotherTenant_Warns_NamingTheKeyTheSchemaAndBothFixes()
    {
        var warnings = Warnings(SqlServerTemplate(Orders(relatedSchema: "acme")), "acme", "beta");

        Assert.That(warnings, Has.Count.EqualTo(1), string.Join("\n", warnings));
        Assert.That(warnings[0], Does.Contain("Template 'TenantBody'")
            .And.Contain("foreign key 'FK_Orders_Customers' on table 'Orders'")
            .And.Contain("names schema 'acme' (RelatedTableSchema 'acme')")
            .And.Contain("every other tenant's copy reaches into 'acme'")
            .And.Contain("Remove RelatedTableSchema so each tenant's key references the table in its own schema")
            .And.Contain("or keep what is shared in a schema that is not a tenant")
            .And.Contain("or exclude 'acme' from the template's SchemaIdentificationScript"));
    }

    [Test]
    public void DataType_QualifiedWithAnotherTenant_Warns_WithTheDataTypeFix()
    {
        var warnings = Warnings(SqlServerTemplate(Orders(phoneType: "[acme].[Phone]")), "acme", "beta");

        Assert.That(warnings, Has.Count.EqualTo(1), string.Join("\n", warnings));
        Assert.That(warnings[0], Does.Contain("column 'Phone' of table 'Orders'")
            .And.Contain("names schema 'acme' (DataType '[acme].[Phone]')")
            .And.Contain("Qualify the type with {{SchemaName}} so each tenant uses its own")
            .And.Contain("or exclude 'acme' from the template's SchemaIdentificationScript"));
    }

    [Test]
    public void Reference_ToTheOnlyTenant_Warns_ThatItBreaksWhenASecondTenantArrives()
    {
        var warnings = Warnings(SqlServerTemplate(Orders(relatedSchema: "acme")), "acme");

        Assert.That(warnings, Has.Count.EqualTo(1), string.Join("\n", warnings));
        Assert.That(warnings[0], Does.Contain("'acme' is the only tenant this template deploys to in this database")
            .And.Contain("once a second tenant is added")
            .And.Contain("or exclude 'acme' from the template's SchemaIdentificationScript"));
    }

    [Test]
    public void EachReference_IntoATenant_WarnsOnce()
    {
        var warnings = Warnings(SqlServerTemplate(Orders(relatedSchema: "acme", phoneType: "beta.Phone")), "acme", "beta", "globex");

        Assert.That(warnings, Has.Count.EqualTo(2), string.Join("\n", warnings));
        Assert.That(warnings, Has.One.Contains("RelatedTableSchema 'acme'"));
        Assert.That(warnings, Has.One.Contains("DataType 'beta.Phone'"));
    }

    [Test]
    public void DomainTypeAndSequence_DataTypes_AreReferencesToo()
    {
        var pg = PostgreSqlTemplate();
        pg.DomainTypes.Add(new PostgreSqlDomainType { Name = "email", Schema = SchemaDefaultResolver.SchemaNameToken, DataType = "acme.citext" });
        pg.Sequences.Add(new PostgreSqlSequence { Name = "order_no", Schema = SchemaDefaultResolver.SchemaNameToken, DataType = "acme.big_id" });
        var sql = SqlServerTemplate();
        sql.SqlServerSequences.Add(new SqlServerSequence { Name = "OrderNo", Schema = SchemaDefaultResolver.SchemaNameToken, DataType = "[acme].[BigId]" });

        Assert.Multiple(() =>
        {
            Assert.That(Warnings(pg, "acme", "beta"), Has.One.Contains("domain type 'email'").And.One.Contains("sequence 'order_no'"));
            Assert.That(Warnings(sql, "acme", "beta"), Has.One.Contains("sequence 'OrderNo'"));
        });
    }

    // ---- Quiet ----

    [Test]
    public void Reference_ToASchemaThatIsNotATenant_IsQuiet()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Warnings(SqlServerTemplate(Orders(relatedSchema: "dbo", phoneType: "common.Phone")), "acme", "beta"), Is.Empty);
            Assert.That(Warnings(PostgreSqlTemplate(PgOrders(relatedSchema: "public", tierType: "common.tier")), "acme", "beta"), Is.Empty);
        });
    }

    [Test]
    public void SchemaNameToken_AndUnqualifiedTypes_AreQuiet()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Warnings(SqlServerTemplate(Orders(phoneType: "{{SchemaName}}.Phone")), "acme", "beta"), Is.Empty);
            Assert.That(Warnings(SqlServerTemplate(Orders(phoneType: "decimal(10, 2)")), "acme", "beta"), Is.Empty);
            Assert.That(Warnings(SqlServerTemplate(Orders(phoneType: "INT IDENTITY(1,1)")), "acme", "beta"), Is.Empty);
            Assert.That(Warnings(PostgreSqlTemplate(PgOrders(tierType: "timestamp(3) with time zone")), "acme", "beta"), Is.Empty);
            Assert.That(Warnings(PostgreSqlTemplate(PgOrders(tierType: "numeric(10,2)[]")), "acme", "beta"), Is.Empty);
        });
    }

    [Test]
    public void NoTenants_IsQuiet()
    {
        Assert.That(Warnings(SqlServerTemplate(Orders(relatedSchema: "acme")) /* nothing discovered */), Is.Empty);
    }

    [Test]
    public void RegularTemplate_IsQuiet()
    {
        var template = SqlServerTemplate(Orders(relatedSchema: "acme"));
        template.SchemaIdentificationScript = null;
        Assert.That(Warnings(template, "acme", "beta"), Is.Empty);
    }

    [Test]
    public void MySqlAndMariaDb_AreQuiet()
    {
        foreach (var platform in new[] { Platform.MySQL, Platform.MariaDb })
        {
            var template = SqlServerTemplate(Orders(relatedSchema: "acme"));
            template.Product = new Product { Platform = platform };
            Assert.That(Warnings(template, "acme", "beta"), Is.Empty, platform.ToString());
        }
    }

    [Test]
    public void AnotherTemplatesTenants_AreNotThisTemplates()
    {
        // The deploy passes each template only the tenants it discovered itself.
        Assert.That(Warnings(SqlServerTemplate(Orders(relatedSchema: "acme")), "beta", "globex"), Is.Empty);
    }

    // ---- How names compare ----

    [Test]
    public void SqlServer_ComparesIgnoringCase_AndUnwrapsBrackets()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Warnings(SqlServerTemplate(Orders(relatedSchema: "[ACME]")), "acme", "beta"), Has.Count.EqualTo(1));
            Assert.That(Warnings(SqlServerTemplate(Orders(phoneType: "Acme.Phone")), "acme", "beta"), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void PostgreSql_ComparesExactly_AsTheNamesAreStored()
    {
        Assert.Multiple(() =>
        {
            // The deploy quotes RelatedTableSchema, so "Acme" is a different schema from acme.
            Assert.That(Warnings(PostgreSqlTemplate(PgOrders(relatedSchema: "Acme")), "acme", "beta"), Is.Empty);
            Assert.That(Warnings(PostgreSqlTemplate(PgOrders(relatedSchema: "Acme")), "Acme", "beta"), Has.Count.EqualTo(1));
            Assert.That(Warnings(PostgreSqlTemplate(PgOrders(relatedSchema: "\"acme\"")), "acme", "beta"), Has.Count.EqualTo(1));
            // A DataType reaches the DDL as written: unquoted folds to lowercase, quoted keeps its case.
            Assert.That(Warnings(PostgreSqlTemplate(PgOrders(tierType: "Acme.customer_tier")), "acme", "beta"), Has.Count.EqualTo(1));
            Assert.That(Warnings(PostgreSqlTemplate(PgOrders(tierType: "\"Acme\".customer_tier")), "acme", "beta"), Is.Empty);
            Assert.That(Warnings(PostgreSqlTemplate(PgOrders(tierType: "\"Acme\".customer_tier[]")), "Acme", "beta"), Has.Count.EqualTo(1));
        });
    }

    // ---- DataType parsing reads the qualifier only ----

    [TestCase("acme.customer_tier", Platform.PostgreSQL, "acme")]
    [TestCase("acme.customer_tier[]", Platform.PostgreSQL, "acme")]
    [TestCase("\"my.schema\".tier", Platform.PostgreSQL, "my.schema")]
    [TestCase("[acme].[Phone]", Platform.SqlServer, "acme")]
    [TestCase("[my.schema].[Phone]", Platform.SqlServer, "my.schema")]
    [TestCase("acme.Phone NOT NULL", Platform.SqlServer, "acme")]
    [TestCase("varchar(20)", Platform.SqlServer, null)]
    [TestCase("[Phone]", Platform.SqlServer, null)]
    [TestCase("numeric(10,2)", Platform.PostgreSQL, null)]
    [TestCase("character varying(20)", Platform.PostgreSQL, null)]
    [TestCase("{{SchemaName}}.tier", Platform.PostgreSQL, null)]
    [TestCase("", Platform.PostgreSQL, null)]
    public void DataTypeSchema_ReadsOnlyTheTypeNamesQualifier(string dataType, Platform platform, string expected)
    {
        Assert.That(CrossTenantReferences.DataTypeSchema(dataType, platform), Is.EqualTo(expected));
    }

    // ---- What --Validate reads from a SchemaIdentificationScript ----

    [Test]
    public void SelectedLiterals_ReadsTheLiteralsSelected_OutsideComments()
    {
        const string script = "-- 'commented'\nSELECT N'acme' UNION ALL SELECT 'o''brien' /* 'blocked' */ UNION ALL SELECT name FROM t WHERE x = 'beta'";
        Assert.That(CrossTenantReferences.SelectedLiterals(script), Is.EqualTo(new[] { "acme", "o'brien" }));
    }

    [TestCase("SELECT * FROM (VALUES ('acme'), ('beta')) v(name)", new[] { "acme", "beta" })]
    [TestCase("SELECT 'acme' AS name, 'x' AS other", new[] { "acme", "x" })]
    // A literal a discovery script filters with is not one of its tenants: the shared schema it keeps out least of all.
    [TestCase("SELECT name FROM sys.schemas WHERE name NOT IN ('dbo', 'main')", new string[0])]
    [TestCase("SELECT name FROM t WHERE status = 'Active' AND name LIKE 'tenant_%'", new string[0])]
    [TestCase("SELECT COALESCE(alias, 'main') FROM t", new string[0])]
    public void SelectedLiterals_SkipsTheLiteralsAScriptFiltersWith(string script, string[] expected)
    {
        Assert.That(CrossTenantReferences.SelectedLiterals(script), Is.EqualTo(expected));
    }
}
