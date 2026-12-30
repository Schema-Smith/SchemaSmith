// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Domain.MariaDb;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Validation.Checks;

/// <summary>
/// Slice 2.1: ShouldApply-aware duplication check. A same-name group at any level is a legitimate
/// variant set (no error) only when EVERY member is gated by a non-empty ShouldApplyExpression;
/// otherwise it's an accidental duplicate (SS-DUP-001, Error). A fully-gated variant set missing
/// VariantName labels on any member gets an advisory SS-DUP-VAR-002 Warning.
/// </summary>
[TestFixture]
public class DuplicationCheckTests
{
    private static Product Product(params string[] templateOrder) => new()
    {
        Name = "Acme",
        Platform = Platform.SqlServer,
        TemplateOrder = templateOrder.ToList()
    };

    private static ValidationContext Context(Product product, params Template[] templates) =>
        new(product, templates, "pkg");

    private static Template TemplateWithTable(string templateName, Table table)
    {
        var template = new Template { Name = templateName };
        template.Tables.Add(table);
        return template;
    }

    [Test]
    public void DuplicateUngatedColumns_AreError()
    {
        var table = new SqlServerTable
        {
            Name = "Customer",
            Columns =
            {
                new SqlServerColumn { Name = "Id", DataType = "int" },
                new SqlServerColumn { Name = "Id", DataType = "int" }
            }
        };
        var ctx = Context(Product(), TemplateWithTable("Main", table));

        var findings = new DuplicationCheck().Run(ctx).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
        Assert.That(findings[0].Code, Is.EqualTo("SS-DUP-001"));
        Assert.That(findings[0].Category, Is.EqualTo("Duplicate"));
        Assert.That(findings[0].Location, Is.EqualTo("Template 'Main' / Table 'Customer'"));
    }

    [Test]
    public void SameNameColumns_AllGated_AreValidVariantSet()
    {
        var table = new SqlServerTable
        {
            Name = "Customer",
            Columns =
            {
                new SqlServerColumn { Name = "Id", DataType = "int", ShouldApplyExpression = "{{IsPartitioned}}", VariantName = "Partitioned" },
                new SqlServerColumn { Name = "Id", DataType = "bigint", ShouldApplyExpression = "{{IsNotPartitioned}}", VariantName = "NotPartitioned" }
            }
        };
        var ctx = Context(Product(), TemplateWithTable("Main", table));

        var findings = new DuplicationCheck().Run(ctx).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void SameNameColumns_MixedGatedAndUngated_AreError()
    {
        var table = new SqlServerTable
        {
            Name = "Customer",
            Columns =
            {
                new SqlServerColumn { Name = "Id", DataType = "int", ShouldApplyExpression = "{{IsPartitioned}}", VariantName = "Partitioned" },
                new SqlServerColumn { Name = "Id", DataType = "bigint" }
            }
        };
        var ctx = Context(Product(), TemplateWithTable("Main", table));

        var findings = new DuplicationCheck().Run(ctx).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
        Assert.That(findings[0].Code, Is.EqualTo("SS-DUP-001"));
    }

    [Test]
    public void VariantSet_AllGated_MissingVariantName_IsWarning()
    {
        var table = new SqlServerTable
        {
            Name = "Customer",
            Columns =
            {
                new SqlServerColumn { Name = "Id", DataType = "int", ShouldApplyExpression = "{{IsPartitioned}}" },
                new SqlServerColumn { Name = "Id", DataType = "bigint", ShouldApplyExpression = "{{IsNotPartitioned}}" }
            }
        };
        var ctx = Context(Product(), TemplateWithTable("Main", table));

        var findings = new DuplicationCheck().Run(ctx).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Warning));
        Assert.That(findings[0].Code, Is.EqualTo("SS-DUP-VAR-002"));
    }

    [Test]
    public void DuplicateUngatedIndexes_AreError()
    {
        var table = new SqlServerTable
        {
            Name = "Customer",
            Columns = { new SqlServerColumn { Name = "Id", DataType = "int" } },
            Indexes =
            {
                new SqlServerIndex { Name = "IX_Customer_Name", IndexColumns = "Name" },
                new SqlServerIndex { Name = "IX_Customer_Name", IndexColumns = "Name DESC" }
            }
        };
        var ctx = Context(Product(), TemplateWithTable("Main", table));

        var findings = new DuplicationCheck().Run(ctx).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
        Assert.That(findings[0].Code, Is.EqualTo("SS-DUP-001"));
        Assert.That(findings[0].Location, Is.EqualTo("Template 'Main' / Table 'Customer'"));
    }

    [Test]
    public void DuplicateTablesInTemplate_Ungated_AreError()
    {
        var template = new Template { Name = "Main" };
        template.Tables.Add(new SqlServerTable { Name = "Customer", Schema = "dbo" });
        template.Tables.Add(new SqlServerTable { Name = "Customer", Schema = "dbo" });
        var ctx = Context(Product(), template);

        var findings = new DuplicationCheck().Run(ctx).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
        Assert.That(findings[0].Code, Is.EqualTo("SS-DUP-001"));
        Assert.That(findings[0].Location, Is.EqualTo("Template 'Main'"));
    }

    [Test]
    public void GatedTableVariants_AreValid()
    {
        var template = new Template { Name = "Main" };
        template.Tables.Add(new SqlServerTable
        {
            Name = "Customer", Schema = "dbo",
            ShouldApplyExpression = "{{IsPartitioned}}", VariantName = "Partitioned"
        });
        template.Tables.Add(new SqlServerTable
        {
            Name = "Customer", Schema = "dbo",
            ShouldApplyExpression = "{{IsNotPartitioned}}", VariantName = "NotPartitioned"
        });
        var ctx = Context(Product(), template);

        var findings = new DuplicationCheck().Run(ctx).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void DifferentSchemaSameTableName_AreNotDuplicates()
    {
        // Two tables named "Customer" but in different explicit schemas are distinct objects —
        // schema-qualification in the grouping key must prevent a false-positive collision.
        var template = new Template { Name = "Main" };
        template.Tables.Add(new SqlServerTable { Name = "Customer", Schema = "dbo" });
        template.Tables.Add(new SqlServerTable { Name = "Customer", Schema = "sales" });
        var ctx = Context(Product(), template);

        var findings = new DuplicationCheck().Run(ctx).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void DuplicateTemplateNamesInTemplateOrder_AreError()
    {
        var product = Product("Main", "Reference", "Main");
        var ctx = Context(product);

        var findings = new DuplicationCheck().Run(ctx).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
        Assert.That(findings[0].Code, Is.EqualTo("SS-DUP-001"));
        Assert.That(findings[0].Location, Is.EqualTo("Product 'Acme' / TemplateOrder"));
    }

    [Test]
    public void CleanPackage_NoFindings()
    {
        var pkg = ValidationTestPackages.Minimal(Platform.SqlServer);
        var ctx = new ValidationContext(pkg.Product, pkg.Templates, "pkg");

        var findings = new DuplicationCheck().Run(ctx).ToList();

        Assert.That(findings, Is.Empty);
    }

    // Declared (modeled) objects were never grouped at all, so two files declaring one object reported
    // nothing -- and the quench would try to create it twice. Each list gets the same ShouldApply-aware rule
    // as tables, keyed by schema-qualified identity.
    private static readonly (string Level, System.Action<Template, string, string, string> Add)[] ModeledLists =
    [
        ("enum type", (t, s, n, g) => t.EnumTypes.Add(new PostgreSqlEnumType { Schema = s, Name = n, ShouldApplyExpression = g })),
        ("domain type", (t, s, n, g) => t.DomainTypes.Add(new PostgreSqlDomainType { Schema = s, Name = n, ShouldApplyExpression = g })),
        ("sequence", (t, s, n, g) => t.Sequences.Add(new PostgreSqlSequence { Schema = s, Name = n, ShouldApplyExpression = g })),
        ("materialized view", (t, s, n, g) => t.MaterializedViews.Add(new PostgreSqlMaterializedView { Schema = s, Name = n, ShouldApplyExpression = g })),
        ("indexed view", (t, s, n, g) => t.IndexedViews.Add(new SqlServerIndexedView { Schema = s, Name = n, ShouldApplyExpression = g })),
        ("event", (t, _, n, g) => t.Events.Add(new MySqlEvent { Name = n, ShouldApplyExpression = g })),
    ];

    private static System.Collections.Generic.IEnumerable<TestCaseData> ModeledListCases() =>
        ModeledLists.Select(l => new TestCaseData(l.Level).SetName($"{{m}}({l.Level})"));

    private static (string Level, System.Action<Template, string, string, string> Add) Modeled(string level) =>
        ModeledLists.Single(l => l.Level == level);

    [TestCaseSource(nameof(ModeledListCases))]
    public void DuplicateUngatedModeledObjects_AreError(string level)
    {
        var template = new Template { Name = "Main" };
        Modeled(level).Add(template, "public", "order_status", null);
        Modeled(level).Add(template, "public", "order_status", null);

        var findings = new DuplicationCheck().Run(Context(Product(), template)).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
        Assert.That(findings[0].Code, Is.EqualTo("SS-DUP-001"));
        Assert.That(findings[0].Message, Does.Contain($"Duplicate {level} name"));
        Assert.That(findings[0].Location, Is.EqualTo("Template 'Main'"));
    }

    [TestCaseSource(nameof(ModeledListCases))]
    public void SameNameModeledObjects_AllGated_AreValidVariantSet_WithoutLabelsWarned(string level)
    {
        var template = new Template { Name = "Main" };
        Modeled(level).Add(template, "public", "order_status", "{{IsEU}}");
        Modeled(level).Add(template, "public", "order_status", "{{IsUS}}");

        var findings = new DuplicationCheck().Run(Context(Product(), template)).ToList();

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-DUP-VAR-002" }));
    }

    [TestCase("enum type")]
    [TestCase("indexed view")]
    public void SameNameModeledObjects_InDifferentSchemas_AreNotDuplicates(string level)
    {
        var template = new Template { Name = "Main" };
        Modeled(level).Add(template, "sales", "order_status", null);
        Modeled(level).Add(template, "billing", "order_status", null);

        Assert.That(new DuplicationCheck().Run(Context(Product(), template)).ToList(), Is.Empty);
    }

    // #570: two same-named policies that both apply failed the deploy (42710). A name may repeat across variants, so the
    // DataDelivery and full-text rule applies: more than one of a name needs a ShouldApplyExpression on every one.
    [TestCase(null, null, true)]
    [TestCase("1 = 1", null, true)]
    [TestCase("1 = 1", "1 = 0", false)]
    public void SameNamedPolicies_AreAnError_UnlessEveryOneIsGated(string firstGate, string secondGate, bool expected)
    {
        var table = new Schema.Domain.PostgreSQL.PostgreSqlTable
        {
            Name = "invoice",
            Policies =
            {
                new Schema.Domain.PostgreSQL.PostgreSqlPolicy { Name = "p", ShouldApplyExpression = firstGate, VariantName = "a" },
                new Schema.Domain.PostgreSQL.PostgreSqlPolicy { Name = "p", ShouldApplyExpression = secondGate, VariantName = "b" }
            }
        };
        var template = new Template { Name = "Main" };
        template.Tables.Add(table);

        var findings = new DuplicationCheck().Run(Context(Product(), template)).Where(f => f.Code == "SS-DUP-001").ToList();

        Assert.That(findings.Count, Is.EqualTo(expected ? 1 : 0));
        if (expected) Assert.That(findings[0].Message, Does.Contain("policy"));
    }
    // PostgreSQL deploys every name quoted, so names that differ only in case are two objects there, and a package declaring
    // both deploys both. Elsewhere the server or the database decides, which a check without a server can only warn about.
    private static Product PostgresProduct() => new() { Name = "Acme", Platform = Platform.PostgreSQL, TemplateOrder = ["Main"] };

    [Test]
    public void OnPostgreSql_NamesThatDifferOnlyInCase_AreNotDuplicates()
    {
        var table = new PostgreSqlTable
        {
            Name = "invoice",
            Columns = { new PostgreSqlColumn { Name = "Id", DataType = "int" }, new PostgreSqlColumn { Name = "id", DataType = "int" } },
            Indexes = { new PostgreSqlIndex { Name = "ix_a", IndexColumns = "Id" }, new PostgreSqlIndex { Name = "IX_A", IndexColumns = "id" } },
            Policies = { new PostgreSqlPolicy { Name = "p" }, new PostgreSqlPolicy { Name = "P" } }
        };
        var template = new Template { Name = "Main" };
        template.Tables.Add(table);
        template.Tables.Add(new PostgreSqlTable { Name = "Invoice" });
        Modeled("enum type").Add(template, "public", "order_status", null);
        Modeled("enum type").Add(template, "public", "ORDER_STATUS", null);

        var findings = new DuplicationCheck().Run(Context(PostgresProduct(), template)).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void OnPostgreSql_TheSameSpellingTwice_IsStillADuplicate()
    {
        var table = new PostgreSqlTable { Name = "invoice", Policies = { new PostgreSqlPolicy { Name = "p" }, new PostgreSqlPolicy { Name = "p" } } };
        var template = new Template { Name = "Main" };
        template.Tables.Add(table);
        Modeled("enum type").Add(template, "public", "order_status", null);
        Modeled("enum type").Add(template, "public", "order_status", null);

        var findings = new DuplicationCheck().Run(Context(PostgresProduct(), template)).ToList();

        Assert.That(findings.Select(f => f.Message), Has.Exactly(1).Contains("Duplicate policy name 'p'")
            .And.Exactly(1).Contains("Duplicate enum type name 'public.order_status'"));
    }

    [Test]
    public void OnMySql_ColumnsThatDifferOnlyInCase_AreDuplicates_AndTablesAreTheServersToDecide()
    {
        var table = new MySqlTable
        {
            Name = "invoice",
            Columns = { new MySqlColumn { Name = "Id", DataType = "int" }, new MySqlColumn { Name = "ID", DataType = "int" } }
        };
        var template = new Template { Name = "Main" };
        template.Tables.Add(table);
        template.Tables.Add(new MySqlTable { Name = "INVOICE" });
        var product = new Product { Name = "Acme", Platform = Platform.MySQL, TemplateOrder = ["Main"] };

        var findings = new DuplicationCheck().Run(Context(product, template)).ToList();

        Assert.That(findings.Select(f => $"{f.Code} {f.Severity} {f.Message}"), Has.Exactly(2).Items
            .And.Exactly(1).StartsWith("SS-DUP-001 Error Duplicate column name")
            .And.Exactly(1).Matches("^SS-DUP-004 Warning .*'invoice'.*'INVOICE'.*lower_case_table_names"));
    }

    [Test]
    public void OnSqlServer_NamesThatDifferOnlyInCase_AreAWarningAtEveryLevel()
    {
        var table = new SqlServerTable
        {
            Name = "Orders", Schema = "dbo",
            Columns = { new SqlServerColumn { Name = "Id", DataType = "int" }, new SqlServerColumn { Name = "id", DataType = "int" } },
            Indexes = { new SqlServerIndex { Name = "IX", IndexColumns = "Id" }, new SqlServerIndex { Name = "ix", IndexColumns = "id" } }
        };
        var template = TemplateWithTable("Main", table);
        template.Tables.Add(new SqlServerTable { Name = "orders", Schema = "dbo" });
        template.SqlServerSequences.Add(new SqlServerSequence { Schema = "dbo", Name = "Sq" });
        template.SqlServerSequences.Add(new SqlServerSequence { Schema = "dbo", Name = "sq" });

        var findings = new DuplicationCheck().Run(Context(Product(), template)).ToList();

        Assert.That(findings.Select(f => $"{f.Code} {f.Severity}"), Is.EqualTo(Enumerable.Repeat("SS-DUP-004 Warning", 4)));
        Assert.That(findings.Select(f => f.Message), Has.Exactly(1).Contains("'dbo.Orders' and 'dbo.orders'").And.Exactly(1).Contains("'dbo.Sq' and 'dbo.sq'")
            .And.Exactly(1).Contains("'Id' and 'id'").And.Exactly(1).Contains("'IX' and 'ix'"));
    }

    [TestCase(null, null, "SS-DUP-001")]
    [TestCase("1 = 1", "1 = 0", "SS-DUP-004")]
    public void OnSqlServer_ANameDeclaredTwice_IsAnErrorBesideAnotherSpelling_UnlessGated(string firstGate, string secondGate, string expected)
    {
        var template = TemplateWithTable("Main", new SqlServerTable { Name = "orders", Schema = "dbo" });
        template.Tables.Add(new SqlServerTable { Name = "Orders", Schema = "dbo", ShouldApplyExpression = firstGate, VariantName = "a" });
        template.Tables.Add(new SqlServerTable { Name = "Orders", Schema = "dbo", ShouldApplyExpression = secondGate, VariantName = "b" });

        Assert.That(new DuplicationCheck().Run(Context(Product(), template)).Select(f => f.Code), Is.EqualTo(new[] { expected }));
    }

    [Test]
    public void OnMariaDb_SequencesThatDifferOnlyInCase_AreAWarning_AndEventsAnError()
    {
        var template = new Template { Name = "Main" };
        foreach (var name in new[] { "Sq", "sq" }) template.MariaDbSequences.Add(new MariaDbSequence { Name = name });
        foreach (var name in new[] { "Ev", "ev" }) template.Events.Add(new MySqlEvent { Name = name });
        var product = new Product { Name = "Acme", Platform = Platform.MariaDb, TemplateOrder = ["Main"] };

        Assert.That(new DuplicationCheck().Run(Context(product, template)).Select(f => f.Code), Is.EqualTo(new[] { "SS-DUP-004", "SS-DUP-001" }));
    }

    [Test]
    public void EveryKindAPackageDeclares_IsAnErrorWhenDeclaredTwiceUngated([Values] bool nested)
    {
        static Finding[] Run(Platform platform, Template template) =>
            new DuplicationCheck().Run(Context(new Product { Name = "Acme", Platform = platform, TemplateOrder = ["Main"] }, template)).ToArray();
        var table = new SqlServerTable { Name = "e", Schema = "dbo", EdgeConstraints = { new EdgeConstraint { Name = "EC" }, new EdgeConstraint { Name = "EC" } } };
        var sqlServer = TemplateWithTable("Main", table);
        if (nested)
        {
            sqlServer.Tables.Clear();
            sqlServer.IndexedViews.Add(new SqlServerIndexedView { Schema = "dbo", Name = "v", Indexes = [new SqlServerIndex { Name = "IX" }, new SqlServerIndex { Name = "IX" }] });
        }
        var postgres = new Template { Name = "Main" };
        if (nested)
            postgres.MaterializedViews.Add(new PostgreSqlMaterializedView { Schema = "public", Name = "mv", Indexes = [new PostgreSqlIndex { Name = "ix" }, new PostgreSqlIndex { Name = "ix" }] });
        else
            postgres.DomainTypes.Add(new PostgreSqlDomainType { Schema = "public", Name = "d", CheckConstraints = [new PostgreSqlDomainConstraint { Name = "ck" }, new PostgreSqlDomainConstraint { Name = "ck" }] });

        Assert.That(Run(Platform.SqlServer, sqlServer).Select(f => f.Code), Is.EqualTo(new[] { "SS-DUP-001" }));
        Assert.That(Run(Platform.PostgreSQL, postgres).Select(f => f.Code), Is.EqualTo(new[] { "SS-DUP-001" }));
    }

    [TestCase("a", "b.c", "a.b", "c", "")]
    [TestCase("a", "b.c", "a", "b.c", "SS-DUP-001 Duplicate table name 'a.\"b.c\"',SS-DUP-001 Duplicate sequence name 'a.\"b.c_seq\"'")]
    public void ADotInASchemaOrAName_DoesNotMakeTwoObjectsOne(string schema, string name, string otherSchema, string otherName, string expected)
    {
        var template = new Template { Name = "Main" };
        foreach (var (s, n) in new[] { (schema, name), (otherSchema, otherName) })
        {
            template.Tables.Add(new PostgreSqlTable { Schema = s, Name = n });
            template.Sequences.Add(new PostgreSqlSequence { Schema = s, Name = n + "_seq" });
        }

        var findings = new DuplicationCheck().Run(Context(new Product { Name = "Acme", Platform = Platform.PostgreSQL, TemplateOrder = ["Main"] }, template));

        Assert.That(string.Join(",", findings.Select(f => $"{f.Code} {f.Message.Split(" at ")[0]}")), Is.EqualTo(expected));
    }

    [TestCase(Platform.MySQL, "SS-DUP-004 The foreign key,SS-DUP-001 event")]
    [TestCase(Platform.MariaDb, "SS-DUP-001 event")]
    public void NamesThatDifferOnlyInAnAccent_AreDuplicatesWhereTheServerHoldsOne(Platform platform, string expected)
    {
        MySqlTable table = platform == Platform.MariaDb ? new MariaDbTable { Name = "t" } : new MySqlTable { Name = "t" };
        foreach (var name in new[] { "Nme", "Nmé" })
        {
            table.ForeignKeys.Add(new MySqlForeignKey { Name = name });
            table.Indexes.Add(new MySqlIndex { Name = name });
        }
        var template = new Template { Name = "Main" };
        template.Tables.Add(table);
        foreach (var name in new[] { "Nme", "Nmé" }) template.Events.Add(new MySqlEvent { Name = name });

        var findings = new DuplicationCheck().Run(Context(new Product { Name = "Acme", Platform = platform, TemplateOrder = ["Main"] }, template)).ToList();

        Assert.That(string.Join(",", findings.Select(f => $"{f.Code} {f.Message.Replace("Duplicate ", "").Split(" name")[0]}")), Is.EqualTo(expected));
        Assert.That(findings.Select(f => f.Message), Has.All.Contains("'Nme' and 'Nmé'"));
    }

    [Test]
    public void OnSqlServer_NamesThatDifferOnlyInAnAccent_AreTheDatabasesToDecide_AndAVoicedKanaIsAnotherLetter()
    {
        var template = new Template { Name = "Main" };
        foreach (var name in new[] { "Nme", "Nmé", "か", "が" }) template.Tables.Add(new SqlServerTable { Name = name, Schema = "dbo" });

        var findings = new DuplicationCheck().Run(Context(Product(), template)).ToList();

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-DUP-004" }));
        Assert.That(findings[0].Message, Does.Contain("'dbo.Nme' and 'dbo.Nmé'").And.Contain("differ only in accents").And.Contain("accent-insensitive"));
    }

    [TestCase("CK_t_a", null, "SS-DUP-001")]
    [TestCase("\"CK_t_a\"", null, "SS-DUP-001")]
    [TestCase("CK_t_b", null, "")]
    [TestCase("CK_t_a", "1 = 0", "SS-DUP-001")]
    public void OnPostgreSql_ACheckNamedLikeTheOneAColumnsCheckExpressionMakes_IsADuplicate(string name, string gate, string expected)
    {
        var table = new PostgreSqlTable { Name = "t", Schema = "public" };
        table.Columns.Add(new PostgreSqlColumn { Name = "a", CheckExpression = "a > 0" });
        table.Columns.Add(new PostgreSqlColumn { Name = "b" });
        table.CheckConstraints.Add(new CheckConstraint { Name = name, Expression = "a > 5", ShouldApplyExpression = gate });

        var findings = new DuplicationCheck().Run(Context(new Product { Name = "Acme", Platform = Platform.PostgreSQL, TemplateOrder = ["Main"] }, TemplateWithTable("Main", table)));

        Assert.That(string.Join(",", findings.Select(f => f.Code)), Is.EqualTo(expected));
    }

    [Test]
    public void OnMySql_ForeignKeysThatDifferInCaseAndInAnAccent_AreAnError()
    {
        var table = new MySqlTable { Name = "t" };
        foreach (var name in new[] { "Nme", "nme", "Nmé" }) table.ForeignKeys.Add(new MySqlForeignKey { Name = name });
        var template = new Template { Name = "Main" };
        template.Tables.Add(table);

        var findings = new DuplicationCheck().Run(Context(new Product { Name = "Acme", Platform = Platform.MySQL, TemplateOrder = ["Main"] }, template));

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-DUP-001" }));
    }

    // ---- SS-DUP-004 for run-once scripts: one record cannot tell the two apart ----

    [TestCase(Platform.SqlServer, TemplateQuenchSlot.Before, "Migs/Fix.sql", "Migs/fix.sql", 1)]
    [TestCase(Platform.MySQL, TemplateQuenchSlot.After, "Migs/Fix.sql", "migs/Fix.sql", 1)]
    [TestCase(Platform.MariaDb, TemplateQuenchSlot.AfterTablesScripts, "Migs/Fix.sql", "Migs/fix.sql", 1)]
    [TestCase(Platform.PostgreSQL, TemplateQuenchSlot.Before, "Migs/Fix.sql", "Migs/fix.sql", 0)]
    [TestCase(Platform.SqlServer, TemplateQuenchSlot.Before, "Migs/Fix [ALWAYS].sql", "Migs/fix [ALWAYS].sql", 0)]
    [TestCase(Platform.SqlServer, TemplateQuenchSlot.Objects, "Views/Vw.sql", "Views/vw.sql", 0)]
    [TestCase(Platform.SqlServer, TemplateQuenchSlot.Before, "Migs/a/Fix.sql", "Migs/b/fix.sql", 0)]
    public void TwoRunOnceScriptsApartOnlyByCase_AreReportedWhereTheRecordCannotHoldBoth(Platform platform, TemplateQuenchSlot slot, string one, string two, int expected)
    {
        var template = new Template { Name = "Main", FilePath = "Templates/Main/Template.json" };
        foreach (var path in new[] { one, two })
        {
            var folder = new TemplateFolder { FolderPath = path[..path.IndexOf('/')], QuenchSlot = slot };
            folder.Scripts.Add(new SqlScript { Name = System.IO.Path.GetFileName(path), FilePath = "Templates/Main/" + path });
            template.ScriptFolders.Add(folder);
        }

        var findings = new DuplicationCheck().Run(Context(new Product { Name = "P", Platform = platform, TemplateOrder = ["Main"] }, template)).ToList();

        Assert.That(findings, Has.Count.EqualTo(expected));
        if (expected == 0) return;
        Assert.That(findings[0].Code, Is.EqualTo("SS-DUP-004"));
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Warning));
        Assert.That(findings[0].Message, Does.Contain($"'{one}'").And.Contain($"'{two}'").And.Contain("refused"));
    }

    // The deploy strips the brackets, so these are one column, and the server refuses the second.
    [Test]
    public void AColumnNamedWithAndWithoutBrackets_IsDeclaredTwice()
    {
        var table = new SqlServerTable { Name = "Sales", Columns = { new SqlServerColumn { Name = "[Total]", DataType = "int" }, new SqlServerColumn { Name = "Total", DataType = "int" } } };

        var findings = new DuplicationCheck().Run(Context(Product(), TemplateWithTable("Main", table))).ToList();

        Assert.That(findings.Select(f => $"{f.Code} {f.Severity}"), Is.EqualTo(new[] { "SS-DUP-001 Error" }));
        Assert.That(findings[0].Message, Does.Contain("'Total'").And.Contain("2 entries"));
    }

    // ---- SS-DUP-005: two script files for one object ----

    private static string[] ScriptFindings(Platform platform, params (string Folder, string File, string Sql, string Gate)[] scripts)
    {
        var template = new Template { Name = "Main" };
        foreach (var (folder, file, sql, gate) in scripts)
        {
            var held = template.ScriptFolders.FirstOrDefault(f => f.FolderPath == folder);
            if (held == null)
            {
                held = new TemplateFolder { FolderPath = folder, ShouldApplyExpression = gate };
                template.ScriptFolders.Add(held);
            }
            var script = new SqlScript { Name = file };
            script.Batches.Add(sql);
            held.Scripts.Add(script);
        }
        var product = new Product { Name = "Acme", Platform = platform, TemplateOrder = ["Main"] };
        return new DuplicationCheck().Run(Context(product, template)).Select(f => $"{f.Code} {f.Severity} {f.Message}").ToArray();
    }

    [TestCase(Platform.SqlServer, "CREATE OR ALTER VIEW dbo.v AS SELECT 1 AS a", "CREATE OR ALTER VIEW [dbo].[v] AS SELECT 2 AS a")]
    [TestCase(Platform.PostgreSQL, "CREATE OR REPLACE FUNCTION f(a integer) RETURNS int LANGUAGE sql AS 'SELECT 1'", "CREATE OR REPLACE FUNCTION public.f(a  integer) RETURNS int LANGUAGE sql AS 'SELECT 2'")]
    [TestCase(Platform.MySQL, "CREATE PROCEDURE p() SELECT 1", "CREATE PROCEDURE `P`() SELECT 2")]
    [TestCase(Platform.MariaDb, "CREATE OR REPLACE TRIGGER tr BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1", "CREATE OR REPLACE TRIGGER tr BEFORE UPDATE ON t FOR EACH ROW SET NEW.a = 1")]
    public void TwoScriptsForOneObject_AreAWarningThatNamesBothFiles(Platform platform, string first, string second)
    {
        var findings = ScriptFindings(platform, ("A", "one.sql", first, null), ("B", "two.sql", second, null));

        Assert.That(findings, Has.Length.EqualTo(1));
        Assert.That(findings[0], Does.StartWith("SS-DUP-005 Warning").And.Contain("A/one.sql").And.Contain("B/two.sql"));
    }

    // The ~2 pair is what SchemaTongs writes for two objects a case-sensitive database holds.
    [TestCase(Platform.SqlServer, "CREATE OR ALTER VIEW dbo.V AS SELECT 1 AS a", "CREATE OR ALTER VIEW dbo.v AS SELECT 1 AS a", null, TestName = "{m}(the ~2 pair)")]
    [TestCase(Platform.MySQL, "CREATE VIEW V AS SELECT 1", "CREATE VIEW v AS SELECT 1", null, TestName = "{m}(a view's case is the server's to say)")]
    [TestCase(Platform.PostgreSQL, "CREATE FUNCTION f(a integer) RETURNS int LANGUAGE sql AS 'SELECT 1'", "CREATE FUNCTION f(a text) RETURNS int LANGUAGE sql AS 'SELECT 1'", null, TestName = "{m}(overloads)")]
    [TestCase(Platform.PostgreSQL, "CREATE TRIGGER t BEFORE INSERT ON a EXECUTE FUNCTION f()", "CREATE TRIGGER t BEFORE INSERT ON b EXECUTE FUNCTION f()", null, TestName = "{m}(one trigger name on two tables)")]
    [TestCase(Platform.SqlServer, "CREATE OR ALTER VIEW dbo.v AS SELECT 1 AS a", "CREATE OR ALTER VIEW dbo.v AS SELECT 2 AS a", "1 = 1", TestName = "{m}(a gated folder)")]
    [TestCase(Platform.SqlServer, "CREATE OR ALTER VIEW dbo.v AS SELECT 1 AS a", "IF 1 = 0 THROW 50000, 'SCHEMASMITH: SHOULD NOT APPLY', 1;\nCREATE OR ALTER VIEW dbo.v AS SELECT 2 AS a", null, TestName = "{m}(a script that can call itself off)")]
    public void TwoScriptsThatMayBeTwoObjectsOrTwoAlternatives_AreNotReported(Platform platform, string first, string second, string gate) =>
        Assert.That(ScriptFindings(platform, ("A", "v.sql", first, null), ("B", "v~2.sql", second, gate)), Is.Empty);

    [TestCase("CREATE OR ALTER PROCEDURE dbo.GetX AS SELECT 1", "CREATE OR ALTER PROCEDURE dbo.getx AS SELECT 2")]
    [TestCase("CREATE OR ALTER VIEW Sales.v AS SELECT 1 AS a", "CREATE OR ALTER VIEW sales.v AS SELECT 2 AS a")]
    public void OnSqlServer_ScriptsWhoseObjectsDifferOnlyInCase_AreAWarningThatOneReplacesTheOther(string first, string second)
    {
        var findings = ScriptFindings(Platform.SqlServer, ("P", "one.sql", first, null), ("P", "two.sql", second, null));

        Assert.That(findings, Has.Length.EqualTo(1));
        Assert.That(findings[0], Does.StartWith("SS-DUP-004 Warning").And.Contain("(P/one.sql)").And.Contain("(P/two.sql)").And.Contain("differ only in case").And.Contain("replaces"));
    }

    [TestCase(Platform.MariaDb, "lower_case_table_names 0 holds both")]
    [TestCase(Platform.MySQL, "MySQL 5.7 holds both")]
    public void TriggersThatDifferOnlyInCase_AreAWarningThatOneIsLost(Platform platform, string where)
    {
        var findings = ScriptFindings(platform, ("T", "a.sql", "CREATE TRIGGER Tr BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1", null),
            ("T", "b.sql", "CREATE TRIGGER tr BEFORE UPDATE ON t FOR EACH ROW SET NEW.a = 1", null));

        Assert.That(findings, Has.Length.EqualTo(1));
        Assert.That(findings[0], Does.StartWith("SS-DUP-004 Warning").And.Contain("'Tr' (T/a.sql)").And.Contain("'tr' (T/b.sql)").And.Contain(where).And.Contain("drops one of them"));
    }

    // ---- SS-DUP-003: PostgreSQL's shared type and relation names ----

    private static Finding[] PgNameClashes(System.Action<Template> build, Platform platform = Platform.PostgreSQL)
    {
        var template = new Template { Name = "Main" };
        build(template);
        var product = new Product { Name = "Acme", Platform = platform, TemplateOrder = ["Main"] };
        return new DuplicationCheck().Run(Context(product, template)).Where(f => f.Code == "SS-DUP-003").ToArray();
    }

    private static PostgreSqlTable PgTable(string name, params string[] indexes)
    {
        var table = new PostgreSqlTable { Name = name, Schema = "public" };
        foreach (var index in indexes) table.Indexes.Add(new PostgreSqlIndex { Name = index, IndexColumns = "id" });
        return table;
    }

    [Test]
    public void OnPostgreSql_AnEnumNamedLikeATable_IsAnError()
    {
        var findings = PgNameClashes(t =>
        {
            t.Tables.Add(PgTable("contacts"));
            Modeled("enum type").Add(t, "public", "contacts", null);
        });

        Assert.That(findings.Select(f => f.Severity), Is.EqualTo(new[] { Severity.Error }));
        Assert.That(findings[0].Message, Does.Contain("enum type").And.Contain("table").And.Contain("'public.contacts'").And.Contain("42710"));
    }

    [Test]
    public void OnPostgreSql_ADomainNamedLikeAMaterializedView_IsAnError()
    {
        var findings = PgNameClashes(t =>
        {
            t.MaterializedViews.Add(new PostgreSqlMaterializedView { Name = "totals", Schema = "public", Definition = "SELECT 1" });
            Modeled("domain type").Add(t, "public", "totals", null);
        });

        Assert.That(findings.Select(f => (f.Severity, f.Message.Contains("42710"))), Is.EqualTo(new[] { (Severity.Error, true) }));
    }

    [Test]
    public void OnPostgreSql_ASequenceOrAnIndexNamedLikeATable_IsAnError()
    {
        var findings = PgNameClashes(t =>
        {
            t.Tables.Add(PgTable("orders"));
            t.Tables.Add(PgTable("lines", "orders"));
            Modeled("sequence").Add(t, "public", "orders", null);
        });

        Assert.That(findings.Select(f => f.Severity), Is.EqualTo(new[] { Severity.Error }));
        Assert.That(findings[0].Message, Does.Contain("the table").IgnoreCase.And.Contain("the index on 'lines'").And.Contain("the sequence").And.Contain("42P07"));
    }

    [Test]
    public void OnPostgreSql_TwoTablesIndexesOfOneName_AreAnError()
    {
        var findings = PgNameClashes(t =>
        {
            t.Tables.Add(PgTable("orders", "ix_created"));
            t.Tables.Add(PgTable("lines", "ix_created"));
        });

        Assert.That(findings.Select(f => f.Message), Has.Exactly(1).StartsWith("The index on 'orders' and the index on 'lines' at ")
            .And.Contains(" are both named 'public.ix_created'").And.Contains("42P07"));
    }

    // Two names read "A and B are both named"; three or more "A, B and C are all named".
    [Test]
    public void OnPostgreSql_TheMessageNamesTwoOrMoreObjectsInOneSentence()
    {
        var two = PgNameClashes(t =>
        {
            t.Tables.Add(PgTable("contacts"));
            Modeled("enum type").Add(t, "public", "contacts", null);
        });
        var three = PgNameClashes(t =>
        {
            t.Tables.Add(PgTable("orders"));
            t.Tables.Add(PgTable("lines", "orders"));
            Modeled("sequence").Add(t, "public", "orders", null);
        });

        Assert.That(two.Single().Message, Does.Match(@"^The \S+( \S+)? and the \S+( \S+)? at .* are both named 'public\.contacts', "));
        Assert.That(three.Single().Message, Does.Match(@"^The [^,]+, the [^,]+ and the [^,]+ at .* are all named 'public\.orders', "));
    }

    [Test]
    public void OnPostgreSql_ASequenceNamedLikeAnEnum_IsAWarning()
    {
        var findings = PgNameClashes(t =>
        {
            Modeled("enum type").Add(t, "public", "status", null);
            Modeled("sequence").Add(t, "public", "status", null);
        });

        Assert.That(findings.Select(f => f.Severity), Is.EqualTo(new[] { Severity.Warning }));
        Assert.That(findings[0].Message, Does.Contain("a sequence still has a row type"));
    }

    [Test]
    public void OnPostgreSql_QuietWhenEveryOneIsAGatedVariant_OrTheNamesDiffer()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PgNameClashes(t =>
            {
                var table = PgTable("contacts");
                table.ShouldApplyExpression = "SELECT 1";
                t.Tables.Add(table);
                Modeled("enum type").Add(t, "public", "contacts", "SELECT 0");
            }), Is.Empty);
            Assert.That(PgNameClashes(t =>
            {
                t.Tables.Add(PgTable("contacts", "ix_contacts"));
                Modeled("enum type").Add(t, "public", "contact_tier", null);
                Modeled("domain type").Add(t, "public", "ix_contacts", null);
            }), Is.Empty, "an index has no row type, so a domain may take its name");
        });
    }

    // Gating one side is not enough: where the gated table deploys, the ungated enum is there too.
    [Test]
    public void OnPostgreSql_OnlyOneOfTheTwoGated_IsStillAnError()
    {
        var findings = PgNameClashes(t =>
        {
            var table = PgTable("contacts");
            table.ShouldApplyExpression = "SELECT 1";
            t.Tables.Add(table);
            Modeled("enum type").Add(t, "public", "contacts", null);
        });

        Assert.That(findings.Select(f => f.Severity), Is.EqualTo(new[] { Severity.Error }));
    }

    [Test]
    public void OnOtherEngines_TheRuleDoesNotApply()
    {
        // The same pair that clashes on PostgreSQL, in a package for another engine.
        Assert.That(PgNameClashes(t =>
        {
            t.Tables.Add(PgTable("contacts"));
            Modeled("enum type").Add(t, "public", "contacts", null);
        }, Platform.MariaDb), Is.Empty);
    }
}
