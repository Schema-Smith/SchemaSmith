// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.SqlServer;

/// <summary>
/// Slice-6 schema-template round-trip integration test (design §7.6, plan Step 6.3).
///
/// <para>The round-trip property in concrete form: build a live source DB with a
/// <c>tenant_seed</c> schema (tables, FKs including one cross-schema to <c>dbo.Countries</c>,
/// a procedure body referencing both <c>tenant_seed.Customers</c> and a cross-schema
/// <c>dbo.GlobalAuditLog</c>, a view, and a check constraint) → run SchemaTongs with
/// <c>Source.Schema = "tenant_seed"</c> into a temp directory → drop and recreate
/// the <c>tenant_seed</c> schema empty → run SchemaQuench against the extracted package
/// (whose stub <c>SchemaIdentificationScript</c> returns <c>'tenant_seed'</c>) → assert
/// the rebuilt schema is structurally equivalent to the original.</para>
///
/// <para>Assertion scope is the highest-signal subset of design §7.6: tables exist with
/// the right columns, FKs preserved (same-schema and the cross-schema literal
/// <c>dbo</c> reference), procedure body still references both <c>tenant_seed.&lt;obj&gt;</c>
/// (via the {{SchemaName}} substitution that resolves back to <c>tenant_seed</c> at quench)
/// and the preserved cross-schema <c>dbo.GlobalAuditLog</c> literal. Indexed views are
/// deferred — SchemaQuench has separate slice-3 coverage for those (B5 regression).</para>
/// </summary>
[Category("SqlServer")]
public class SchemaTemplateRoundTripTests
{
    private const string SourceSchema = "tenant_seed";
    private const string TemplateName = "TenantBody";
    private const string ProductName = "RoundTripProduct";

    private string _integrationDb = "";
    private string _connectionString;
    private string _tempProductPath;
    private string _server;

    [OneTimeSetUp]
    public void OneTimeSetup()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var connProps = ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties");
        _server = config["SqlServer:Server"];
        _connectionString = ConnectionString.Build(Platform.SqlServer, _server, "master",
            config["SqlServer:User"], config["SqlServer:Password"], config["SqlServer:Port"], connProps);
        _integrationDb = GenerateUniqueDBName("TongsRoundTrip");

        CreateSourceDatabase();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        DropTestDatabase();
        if (!string.IsNullOrEmpty(_tempProductPath) && Directory.Exists(_tempProductPath))
        {
            try { Directory.Delete(_tempProductPath, recursive: true); }
            catch { /* best effort — temp cleanup */ }
        }
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    [Test]
    public void SchemaTongs_Extract_Then_SchemaQuench_Rebuild_Yields_Structurally_Equivalent_Schema()
    {
        _tempProductPath = Path.Combine(Path.GetTempPath(),
            $"SchemaTongsRoundTrip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempProductPath);

        var errorLog = Substitute.For<ILog>();
        var progressLog = Substitute.For<ILog>();
        var environment = Substitute.For<IEnvironment>();
        var config = BuildConfig();

        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            FactoryContainer.Register<IConfigurationRoot>(config);
            FactoryContainer.Register(environment);
            LogFactory.Register("ErrorLog", errorLog);
            LogFactory.Register("ProgressLog", progressLog);

            try
            {
                // ----- Step 1: extract -----
                var tongs = new SchemaTongs(Platform.SqlServer);
                tongs.CastTemplate();

                // Sanity: the package was produced.
                var productJsonPath = Path.Combine(_tempProductPath, "Product.json");
                Assert.That(File.Exists(productJsonPath), Is.True,
                    "Product.json must exist after SchemaTongs extraction.");
                var templatePath = Path.Combine(_tempProductPath, "Templates", TemplateName);
                Assert.That(File.Exists(Path.Combine(templatePath, "Template.json")), Is.True,
                    "Template.json must exist in the generated template folder.");
                var customersJson = Path.Combine(templatePath, "Tables", "Customers.json");
                var ordersJson = Path.Combine(templatePath, "Tables", "Orders.json");
                Assert.That(File.Exists(customersJson), Is.True,
                    "Customers.json must be emitted with no schema prefix in the filename.");
                Assert.That(File.Exists(ordersJson), Is.True,
                    "Orders.json must be emitted with no schema prefix in the filename.");

                // The cross-schema FK literal must be preserved in the Orders.json (design §7.2).
                var ordersJsonContent = File.ReadAllText(ordersJson);
                Assert.That(ordersJsonContent, Does.Contain("dbo"),
                    "Cross-schema FK to dbo.Countries must preserve the [dbo] literal in RelatedTableSchema.");

                // The procedure body must collapse same-schema refs to {{SchemaName}} and preserve
                // the cross-schema dbo.GlobalAuditLog reference (design §7.3).
                var procSqlPath = Path.Combine(templatePath, "Procedures", "GetCustomerOrders.sql");
                Assert.That(File.Exists(procSqlPath), Is.True,
                    "Procedure file must be emitted with no schema prefix in the filename.");
                var procBody = File.ReadAllText(procSqlPath);
                Assert.That(procBody, Does.Contain("{{SchemaName}}"),
                    "Procedure body must contain {{SchemaName}} after extraction (source-schema refs rewritten).");
                Assert.That(procBody, Does.Contain("dbo"),
                    "Procedure body must still contain the cross-schema dbo.GlobalAuditLog reference.");
                Assert.That(procBody, Does.Not.Contain($"[{SourceSchema}]"),
                    "Procedure body must no longer contain the bracketed source-schema literal.");

                // #272: the mixed-bracket form [tenant_seed].Customers (bracketed schema, bare
                // object — what the SSMS view designer emits) must also rewrite the schema half
                // to {{SchemaName}}. Before the fix this survived un-rewritten and the package
                // failed to quench with "Invalid object name 'tenant_seed.Customers'".
                var mixedViewPath = Path.Combine(templatePath, "Views", "MixedRefView.sql");
                Assert.That(File.Exists(mixedViewPath), Is.True,
                    "MixedRefView.sql must be emitted with no schema prefix in the filename.");
                var mixedViewBody = File.ReadAllText(mixedViewPath);
                Assert.That(mixedViewBody, Does.Contain("[{{SchemaName}}].Customers")
                    .Or.Contain("[{{SchemaName}}].[Customers]"),
                    "Mixed-bracket [tenant_seed].Customers must rewrite the schema half to {{SchemaName}} (#272).");
                Assert.That(mixedViewBody, Does.Not.Contain($"[{SourceSchema}].Customers"),
                    "The bracketed-schema / bare-object source reference must not survive extraction (#272).");

                // ----- Step 2: drop and recreate the source schema empty -----
                DropAndRecreateTenantSchema();

                // ----- Step 3: re-deploy via SchemaQuench against the extracted package -----
                // Switch from extraction (Source:*) to quench (Target:*) by re-pointing
                // SchemaPackagePath. The same registered IConfigurationRoot serves both phases.
                config["SchemaPackagePath"] = _tempProductPath;
                config["SchemaSmith.CompletedMigrationScripts:Path"] = ""; // safety
                Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints(ProductName);

                // Reset received-calls on the progress log so we can scope log assertions to the
                // re-deploy phase.
                progressLog.ClearReceivedCalls();

                SchemaQuench.Program.Main(["SkipKindlingForge"]);

                // The schema must not have errored.
                progressLog.DidNotReceive().Error(Arg.Any<string>());
                environment.DidNotReceive().Exit(2);
                environment.DidNotReceive().Exit(3);

                // ----- Step 4: assert structural equivalence -----
                AssertTableExists(SourceSchema, "Customers");
                AssertTableExists(SourceSchema, "Orders");

                // Customer columns survived.
                var customerCols = QueryRows(@$"
SELECT c.name + ':' + ty.name
  FROM sys.columns c
  INNER JOIN sys.tables t ON c.object_id = t.object_id
  INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
  INNER JOIN sys.types ty ON c.user_type_id = ty.user_type_id
  WHERE s.name = '{SourceSchema}' AND t.name = 'Customers'
  ORDER BY c.column_id");
                Assert.That(customerCols, Is.EquivalentTo(new[]
                {
                    "CustomerID:int",
                    "Name:nvarchar"
                }), "Customers column shape must match the original.");

                // Orders FKs: same-schema FK_Orders_Customers AND cross-schema FK_Orders_Countries.
                var sameIterationFk = ScalarCount(@$"
SELECT COUNT(*) FROM sys.foreign_keys fk
  INNER JOIN sys.tables ft ON fk.parent_object_id = ft.object_id
  INNER JOIN sys.schemas fs ON ft.schema_id = fs.schema_id
  INNER JOIN sys.tables rt ON fk.referenced_object_id = rt.object_id
  INNER JOIN sys.schemas rs ON rt.schema_id = rs.schema_id
WHERE fs.name = '{SourceSchema}' AND ft.name = 'Orders' AND fk.name = 'FK_Orders_Customers'
  AND rs.name = '{SourceSchema}' AND rt.name = 'Customers'");
                Assert.That(sameIterationFk, Is.EqualTo(1),
                    "Same-iteration FK FK_Orders_Customers must be recreated pointing back to tenant_seed.Customers.");

                var crossSchemaFk = ScalarCount(@$"
SELECT COUNT(*) FROM sys.foreign_keys fk
  INNER JOIN sys.tables ft ON fk.parent_object_id = ft.object_id
  INNER JOIN sys.schemas fs ON ft.schema_id = fs.schema_id
  INNER JOIN sys.tables rt ON fk.referenced_object_id = rt.object_id
  INNER JOIN sys.schemas rs ON rt.schema_id = rs.schema_id
WHERE fs.name = '{SourceSchema}' AND ft.name = 'Orders' AND fk.name = 'FK_Orders_Countries'
  AND rs.name = 'dbo' AND rt.name = 'Countries'");
                Assert.That(crossSchemaFk, Is.EqualTo(1),
                    "Cross-schema FK FK_Orders_Countries must be recreated pointing at dbo.Countries.");

                // Procedure body: after the engine substitutes {{SchemaName}} back to tenant_seed,
                // we should see references to both tenant_seed.Customers AND dbo.GlobalAuditLog.
                var procDefinition = ScalarString(@$"
SELECT m.definition
  FROM sys.sql_modules m
  INNER JOIN sys.objects o ON m.object_id = o.object_id
  INNER JOIN sys.schemas s ON o.schema_id = s.schema_id
  WHERE s.name = '{SourceSchema}' AND o.name = 'GetCustomerOrders'");
                Assert.That(procDefinition, Is.Not.Null.And.Not.Empty,
                    "GetCustomerOrders procedure must be redeployed.");
                // The engine emits `<schema>.[Customers]` after the {{SchemaName}} token resolves —
                // schema half is bare, object half stays bracketed. Match the substring without
                // pinning the bracket style on the schema half.
                Assert.That(procDefinition, Does.Contain($"{SourceSchema}.[Customers]")
                    .Or.Contain($"[{SourceSchema}].[Customers]")
                    .Or.Contain($"{SourceSchema}.Customers"),
                    "Procedure body must reference tenant_seed.Customers after {{SchemaName}} resolves.");
                Assert.That(procDefinition, Does.Contain("[dbo].[GlobalAuditLog]")
                    .Or.Contain("dbo.[GlobalAuditLog]")
                    .Or.Contain("dbo.GlobalAuditLog"),
                    "Procedure body must still reference dbo.GlobalAuditLog (cross-schema literal preserved).");

                // View redeployed.
                var viewDefinition = ScalarString(@$"
SELECT m.definition
  FROM sys.sql_modules m
  INNER JOIN sys.views v ON m.object_id = v.object_id
  INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
  WHERE s.name = '{SourceSchema}' AND v.name = 'CustomerOrders'");
                Assert.That(viewDefinition, Is.Not.Null.And.Not.Empty,
                    "CustomerOrders view must be redeployed.");
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
    }

    // #796: a template extracted from one tenant kept that tenant's schema in a column's type and in a temporal table's history
    // table, so every tenant it deployed to used the first tenant's type and history table. Extracted from tenant_a and
    // deployed to tenant_b, every reference has to land in tenant_b; tenant_a stays in place, so a reference to it would
    // still deploy and is caught here.
    [Test]
    public void ATemplateExtractedFromOneTenant_DeploysEveryReferenceIntoTheTenantItDeploysTo()
    {
        // The tenant's name needs brackets, so every reference the template writes to it must be bracketed.
        const string from = "xt796_a", to = "xt796-b";
        var productPath = Path.Join(Path.GetTempPath(), $"SchemaTongsTenantRefs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(productPath);
        var edges = Convert.ToInt32(ScalarString("SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))")) >= 15;
        Exec($"EXEC('CREATE SCHEMA [{from}]'); EXEC('CREATE SCHEMA [{to}]'); EXEC('CREATE TYPE [{from}].[Phone] FROM VARCHAR(20) NULL');" +
             $"EXEC sys.sp_addextendedproperty @name = N'MS_Description', @value = N'A phone number', @level0type = N'SCHEMA', @level0name = N'{from}', @level1type = N'TYPE', @level1name = N'Phone';");
        // Alias types whose names DDL takes only bracketed: a space, a parenthesis, a dot, a keyword, and a dbo type, whose
        // schema extraction leaves out.
        Exec($"EXEC('CREATE TYPE [{from}].[My Code] FROM INT NULL'); EXEC('CREATE TYPE [{from}].[Code (eu)] FROM INT NULL');" +
             $"EXEC('CREATE TYPE [{from}].[a.b] FROM INT NULL'); EXEC('CREATE TYPE [{from}].[Order] FROM INT NULL');" +
             // A name holding a column option's word, which the comparison must not read as the option.
             $"EXEC('CREATE TYPE [{from}].[Row Identity] FROM INT NULL');" +
             "IF TYPE_ID('dbo.[xt808 Plain]') IS NULL EXEC('CREATE TYPE dbo.[xt808 Plain] FROM INT NULL');");
        Exec($@"
CREATE TABLE [{from}].[Contacts] (
    [ContactID] INT NOT NULL CONSTRAINT [PK_Contacts] PRIMARY KEY,
    [Phone] [{from}].[Phone] NULL,
    [Spaced] [{from}].[My Code] NULL,
    [Paren] [{from}].[Code (eu)] NULL,
    [Dotted] [{from}].[a.b] NULL,
    [Keyword] [{from}].[Order] NULL,
    [RowIdent] [{from}].[Row Identity] NULL,
    [Plain] dbo.[xt808 Plain] NULL,
    [ValidFrom] DATETIME2 GENERATED ALWAYS AS ROW START NOT NULL,
    [ValidTo] DATETIME2 GENERATED ALWAYS AS ROW END NOT NULL,
    PERIOD FOR SYSTEM_TIME ([ValidFrom], [ValidTo]))
  WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = [{from}].[ContactsArchive]));");
        Exec($"CREATE VIEW [{from}].[ContactPhones] AS SELECT [ContactID], [Phone] FROM [{from}].[Contacts];");
        Exec($@"
CREATE XML SCHEMA COLLECTION [{from}].[NoteSchema] AS N'<xs:schema xmlns:xs=""http://www.w3.org/2001/XMLSchema""><xs:element name=""note"" type=""xs:string""/></xs:schema>';
EXEC('CREATE TABLE [{from}].[Notes] ([NoteID] INT NOT NULL CONSTRAINT [PK_Notes] PRIMARY KEY, [Body] XML([{from}].[NoteSchema]) NULL)');");
        // The policy also covers a shared schema's table, whose name sorts after the first tenant's and before the second's.
        // Its script puts the schema in string literals, which kept naming the tenant it was extracted from, #926.
        Exec($@"
EXEC('CREATE SCHEMA [xt796_z]');
CREATE TABLE [xt796_z].[SharedOrders] ([OrderID] INT NOT NULL, [Region] SYSNAME NOT NULL);
CREATE TABLE [{from}].[Orders] ([OrderID] INT NOT NULL CONSTRAINT [PK_Orders926] PRIMARY KEY, [Region] SYSNAME NOT NULL);
EXEC('CREATE FUNCTION [{from}].[fnRegion](@Region SYSNAME) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @Region = CONVERT(SYSNAME, SESSION_CONTEXT(N''region''))');
EXEC('CREATE SECURITY POLICY [{from}].[OrdersPolicy] ADD FILTER PREDICATE [{from}].[fnRegion]([Region]) ON [{from}].[Orders], ADD BLOCK PREDICATE [{from}].[fnRegion]([Region]) ON [{from}].[Orders] AFTER INSERT, ADD FILTER PREDICATE [{from}].[fnRegion]([Region]) ON [xt796_z].[SharedOrders] WITH (STATE = ON)');
CREATE SYNONYM [{from}].[AllOrders] FOR [{from}].[Orders];");
        // Edge constraints arrived in SQL Server 2019.
        if (edges)
            Exec($@"
CREATE TABLE [{from}].[Person] ([PersonID] INT NOT NULL CONSTRAINT [PK_Person] PRIMARY KEY) AS NODE;
EXEC('CREATE TABLE [{from}].[Knows] ([Since] INT NULL, CONSTRAINT [EC_Knows] CONNECTION ([{from}].[Person] TO [{from}].[Person])) AS EDGE');");

        var progressLog = Substitute.For<ILog>();
        var environment = Substitute.For<IEnvironment>();
        var castSettings = new Dictionary<string, string>
        {
            ["ShouldCast:Procedures"] = "false", ["ShouldCast:Functions"] = "true", ["ShouldCast:UserDefinedTypes"] = "true", ["ShouldCast:XMLSchemaCollections"] = "true",
            // The guarded-stub form, whose guard and stub are string literals.
            ["ShouldCast:ModuleSyntax"] = "Legacy"
        };
        var config = BuildConfig(from, productPath, "TenantRefProduct", castSettings);
        // Built before anything runs: the settings are read from the test configuration, which a run replaces.
        var fromTenantPath = Path.Join(Path.GetTempPath(), $"SchemaTongsTenantRefsBack_{Guid.NewGuid():N}");
        Directory.CreateDirectory(fromTenantPath);
        var fromTenant = BuildConfig(to, fromTenantPath, "TenantRefProduct", castSettings);
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            FactoryContainer.Register<IConfigurationRoot>(config);
            FactoryContainer.Register(environment);
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", progressLog);
            try
            {
                new SchemaTongs(Platform.SqlServer).CastTemplate();

                var templatePath = Path.Join(productPath, "Templates", TemplateName);
                // Template.json's discovery stub returns the source schema; it is replaced below.
                var leftovers = Directory.GetFiles(templatePath, "*.*", SearchOption.AllDirectories)
                    .Where(f => !f.Contains(".json-schemas") && Path.GetFileName(f) != "Template.json" && File.ReadAllText(f).Contains(from)).ToList();
                Assert.That(leftovers, Is.Empty, $"no extracted file names {from}");
                Assert.That(SchemaTemplateLiterals.TokensNotEscapedWhenReplaced(templatePath), Is.Empty,
                    "a {{SchemaName}} inside a string literal follows its opening quote, so a tenant name with a quote in it is escaped");
                // Each part bracketed only where DDL needs it: an ordinary name reads as it always has.
                var columnTypes = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Directory.GetFiles(Path.Join(templatePath, "Tables"), "*Contacts.json").Single()))
                    ["Columns"]!.ToDictionary(c => (string)c["Name"], c => (string)c["DataType"]);
                Assert.That(columnTypes, Does.ContainKey("[Phone]").WithValue("[{{SchemaName}}].Phone")
                    .And.ContainKey("[Spaced]").WithValue("[{{SchemaName}}].[My Code]")
                    .And.ContainKey("[Paren]").WithValue("[{{SchemaName}}].[Code (eu)]")
                    .And.ContainKey("[Dotted]").WithValue("[{{SchemaName}}].[a.b]")
                    .And.ContainKey("[Keyword]").WithValue("[{{SchemaName}}].[Order]")
                    .And.ContainKey("[RowIdent]").WithValue("[{{SchemaName}}].[Row Identity]")
                    .And.ContainKey("[Plain]").WithValue("[xt808 Plain]"));

                var templateJsonPath = Path.Join(templatePath, "Template.json");
                var templateJson = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(templateJsonPath));
                templateJson["SchemaIdentificationScript"] = $"SELECT '{to}'";
                File.WriteAllText(templateJsonPath, templateJson.ToString());

                // SQL Server enables one policy per table, and both tenants' cover the shared one.
                Exec($"ALTER SECURITY POLICY [{from}].[OrdersPolicy] WITH (STATE = OFF)");
                config["SchemaPackagePath"] = productPath;
                Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints("TenantRefProduct");
                progressLog.ClearReceivedCalls();
                SchemaQuench.Program.Main(["SkipKindlingForge"]);
                progressLog.DidNotReceive().Error(Arg.Any<string>());
                environment.DidNotReceive().Exit(2);
                environment.DidNotReceive().Exit(3);
                var firstDeploy = DeployedChanges.Read();

                Assert.Multiple(() =>
                {
                    Assert.That(firstDeploy.Instrumented, Is.True, "the first deploy read its change audit");
                    Assert.That(firstDeploy.Changes, Has.Some.Contains("Contacts").And.Some.EndsWith(" created"),
                        "the first deploy recorded what it created, so the second's empty list is a real reading");
                    Assert.That(ScalarString($@"
SELECT SCHEMA_NAME(ty.schema_id) FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
 WHERE c.[object_id] = OBJECT_ID('[{to}].[Contacts]') AND c.name = 'Phone'"), Is.EqualTo(to), "the column's type is the tenant's own");
                    foreach (var (column, type) in new[] { ("Spaced", $"{to}.My Code"), ("Paren", $"{to}.Code (eu)"), ("Dotted", $"{to}.a.b"),
                                                           ("Keyword", $"{to}.Order"), ("RowIdent", $"{to}.Row Identity"), ("Plain", "dbo.xt808 Plain") })
                        Assert.That(ScalarString($@"
SELECT SCHEMA_NAME(ty.schema_id) + '.' + ty.name FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
 WHERE c.[object_id] = OBJECT_ID('[{to}].[Contacts]') AND c.name = '{column}'"), Is.EqualTo(type),
                            $"{column} is created from the extracted file, of its own type");
                    Assert.That(ScalarString($@"
SELECT SCHEMA_NAME(h.schema_id) + '.' + h.name FROM sys.tables t JOIN sys.tables h ON h.[object_id] = t.history_table_id
 WHERE t.[object_id] = OBJECT_ID('[{to}].[Contacts]')"), Is.EqualTo($"{to}.ContactsArchive"), "the history table is the tenant's own");
                    Assert.That(ScalarString($@"
SELECT CONVERT(NVARCHAR(100), value) FROM sys.fn_listextendedproperty(N'MS_Description', N'SCHEMA', N'{to}', N'TYPE', N'Phone', NULL, NULL)"),
                        Is.EqualTo("A phone number"), "the type's description is on the tenant's own type");
                    Assert.That(ScalarCount($"SELECT COUNT(*) FROM sys.views WHERE [object_id] = OBJECT_ID('[{to}].[ContactPhones]')"), Is.EqualTo(1),
                        "the view's guarded stub is created in the tenant's own schema");
                    Assert.That(ScalarString($@"
SELECT SCHEMA_NAME(x.schema_id) FROM sys.columns c JOIN sys.xml_schema_collections x ON x.xml_collection_id = c.xml_collection_id
 WHERE c.[object_id] = OBJECT_ID('[{to}].[Notes]') AND c.name = 'Body'"), Is.EqualTo(to), "the typed XML column uses the tenant's own schema collection");
                    Assert.That(ScalarString($@"
SELECT CONVERT(NVARCHAR(1), p.is_enabled) + '|' + SCHEMA_NAME(p.schema_id) + '|' + MAX(CASE WHEN OBJECT_NAME(sp.target_object_id) = 'Orders' THEN OBJECT_SCHEMA_NAME(sp.target_object_id) END) + '|' + CONVERT(NVARCHAR(9), COUNT(*))
  FROM sys.security_policies p JOIN sys.security_predicates sp ON sp.[object_id] = p.[object_id]
 WHERE p.[object_id] = OBJECT_ID('[{to}].[OrdersPolicy]') GROUP BY p.is_enabled, p.schema_id"), Is.EqualTo($"1|{to}|{to}|3"),
                        "the tenant has its own row-level security policy, on its own table");
                    Assert.That(ScalarString($"SELECT base_object_name FROM sys.synonyms WHERE [object_id] = OBJECT_ID('[{to}].[AllOrders]')"),
                        Is.EqualTo($"[{to}].[Orders]"), "the synonym is the tenant's own and names its own table");
                    if (edges)
                        Assert.That(ScalarString($@"
SELECT OBJECT_SCHEMA_NAME(cl.from_object_id) + '|' + OBJECT_SCHEMA_NAME(cl.to_object_id)
  FROM sys.edge_constraints ec JOIN sys.edge_constraint_clauses cl ON cl.[object_id] = ec.[object_id]
 WHERE ec.parent_object_id = OBJECT_ID('[{to}].[Knows]')"), Is.EqualTo($"{to}|{to}"), "the edge connects the tenant's own nodes");
                });

                // Deployed again, the tenant matches its template: the deploy succeeds and nothing reads as changed.
                var policy = ScalarString($"SELECT CONVERT(NVARCHAR(20), OBJECT_ID('[{to}].[OrdersPolicy]'))");
                progressLog.ClearReceivedCalls();
                SchemaQuench.Program.Main(["SkipKindlingForge"]);
                progressLog.DidNotReceive().Error(Arg.Any<string>());
                environment.DidNotReceive().Exit(2);
                var redeploy = DeployedChanges.Read();
                Assert.Multiple(() =>
                {
                    Assert.That(redeploy.RunId, Is.Not.Null.And.Not.EqualTo(firstDeploy.RunId), "the summary is the second deploy's");
                    Assert.That(redeploy.Instrumented, Is.True, "the second deploy read its change audit");
                    Assert.That(redeploy.Changes, Is.Empty, "a second deploy of the same template changes nothing");
                    Assert.That(ScalarString($"SELECT CONVERT(NVARCHAR(20), OBJECT_ID('[{to}].[OrdersPolicy]'))"), Is.EqualTo(policy).And.Not.Null,
                        "an unchanged policy is not dropped and created again");
                });

                // The policy binds its predicate function: a change to the function drops the policy and puts it back, so the
                // deploy must know the policy from its extracted script.
                var predicateFile = Directory.GetFiles(templatePath, "*fnRegion.sql", SearchOption.AllDirectories).Single();
                File.WriteAllText(predicateFile, File.ReadAllText(predicateFile).Replace("SELECT 1 AS ok", "SELECT 2 AS ok"));
                progressLog.ClearReceivedCalls();
                SchemaQuench.Program.Main(["SkipKindlingForge"]);
                progressLog.DidNotReceive().Error(Arg.Any<string>());
                environment.DidNotReceive().Exit(2);
                Assert.Multiple(() =>
                {
                    Assert.That(ScalarString($"SELECT OBJECT_DEFINITION(OBJECT_ID('[{to}].[fnRegion]'))"), Does.Contain("SELECT 2 AS ok"), "the function changed");
                    Assert.That(ScalarString($"SELECT CONVERT(NVARCHAR(1), is_enabled) FROM sys.security_policies WHERE [object_id] = OBJECT_ID('[{to}].[OrdersPolicy]')"), Is.EqualTo("1"),
                        "and the tenant's policy is back and on");
                });

                // Extracted again from the tenant it deployed to, whose name needs brackets, the template reads the same.
                FactoryContainer.Clear();
                LogFactory.Clear();
                FactoryContainer.Register<IConfigurationRoot>(fromTenant);
                FactoryContainer.Register(environment);
                LogFactory.Register("ErrorLog", Substitute.For<ILog>());
                LogFactory.Register("ProgressLog", progressLog);
                new SchemaTongs(Platform.SqlServer).CastTemplate();
                static Dictionary<string, string> Extracted(string path) =>
                    Directory.GetFiles(Path.Join(path, "Templates", TemplateName), "*.*", SearchOption.AllDirectories)
                        .Where(f => !f.Contains(".json-schemas") && Path.GetFileName(f) != "Template.json")
                        .ToDictionary(f => Path.GetRelativePath(Path.Join(path, "Templates", TemplateName), f), File.ReadAllText);
                var first = Extracted(productPath);
                var second = Extracted(fromTenantPath);
                Assert.Multiple(() =>
                {
                    Assert.That(second.Keys, Is.EquivalentTo(first.Keys), "the same files come back");
                    foreach (var (file, text) in first)
                        Assert.That(second.GetValueOrDefault(file), Is.EqualTo(text), $"{file} reads the same extracted from the tenant");
                });
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
                try { Directory.Delete(productPath, recursive: true); } catch (IOException) { /* temp cleanup */ }
                try { Directory.Delete(fromTenantPath, recursive: true); } catch (IOException) { /* temp cleanup */ }
                Exec($@"
DECLARE @sql NVARCHAR(MAX) = N'';
SELECT @sql = @sql + 'DROP ' + CASE [type] WHEN 'SP' THEN 'SECURITY POLICY ' WHEN 'SN' THEN 'SYNONYM ' ELSE 'FUNCTION ' END + QUOTENAME(SCHEMA_NAME(schema_id)) + '.' + QUOTENAME(name) + ';'
  FROM sys.objects WHERE [type] IN ('SP', 'SN', 'IF') AND SCHEMA_NAME(schema_id) IN ('{from}', '{to}') ORDER BY CASE [type] WHEN 'SP' THEN 0 ELSE 1 END;
EXEC sp_executesql @sql;
SET @sql = N'';
SELECT @sql = @sql + 'ALTER TABLE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + '.' + QUOTENAME(name) + ' SET (SYSTEM_VERSIONING = OFF);'
  FROM sys.tables WHERE temporal_type = 2 AND SCHEMA_NAME(schema_id) IN ('{from}', '{to}');
EXEC sp_executesql @sql;
SET @sql = N'';
SELECT @sql = @sql + 'DROP VIEW ' + QUOTENAME(SCHEMA_NAME(schema_id)) + '.' + QUOTENAME(name) + ';'
  FROM sys.views WHERE SCHEMA_NAME(schema_id) IN ('{from}', '{to}');
EXEC sp_executesql @sql;
SET @sql = N'';
SELECT @sql = @sql + 'DROP TABLE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + '.' + QUOTENAME(name) + ';'
  FROM sys.tables WHERE SCHEMA_NAME(schema_id) IN ('{from}', '{to}') ORDER BY CASE WHEN is_edge = 1 THEN 0 ELSE 1 END;
EXEC sp_executesql @sql;
SET @sql = N'';
SELECT @sql = @sql + 'DROP XML SCHEMA COLLECTION ' + QUOTENAME(SCHEMA_NAME(schema_id)) + '.' + QUOTENAME(name) + ';'
  FROM sys.xml_schema_collections WHERE SCHEMA_NAME(schema_id) IN ('{from}', '{to}');
EXEC sp_executesql @sql;
SET @sql = N'';
SELECT @sql = @sql + 'DROP TYPE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + '.' + QUOTENAME(name) + ';'
  FROM sys.types WHERE is_user_defined = 1 AND SCHEMA_NAME(schema_id) IN ('{from}', '{to}');
EXEC sp_executesql @sql;
IF TYPE_ID('dbo.[xt808 Plain]') IS NOT NULL EXEC('DROP TYPE dbo.[xt808 Plain]');
IF OBJECT_ID('[xt796_z].[SharedOrders]') IS NOT NULL DROP TABLE [xt796_z].[SharedOrders];
IF SCHEMA_ID('xt796_z') IS NOT NULL EXEC('DROP SCHEMA [xt796_z]');
IF SCHEMA_ID('{from}') IS NOT NULL EXEC('DROP SCHEMA [{from}]');
IF SCHEMA_ID('{to}') IS NOT NULL EXEC('DROP SCHEMA [{to}]');
IF OBJECT_ID('SchemaSmith.ProductOwnership', 'U') IS NOT NULL DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName = 'TenantRefProduct';");
            }
        }
    }

    // SQL Server matches a schema name without case in a case-insensitive database, so settings that spell the source
    // schema one way, a catalog that spells it another and an expression that spells it a third all name one schema;
    // every reference is the tenant's. The fixture database is case-sensitive, so this one gets its own.
    [Test]
    public void ASourceSchemaSpelledInAnotherCase_IsStillRewrittenToTheTenant()
    {
        const string from = "Xt796_c", to = "xt796_d";
        var database = $"TongsCaseInsensitive_{Guid.NewGuid():N}"[..40];
        var productPath = Path.Join(Path.GetTempPath(), $"SchemaTongsTenantCase_{Guid.NewGuid():N}");
        Directory.CreateDirectory(productPath);
        void Run(string sql, bool inDatabase = true)
        {
            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
            conn.Open();
            if (inDatabase) conn.ChangeDatabase(database);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        string Read(string sql)
        {
            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(database);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar()?.ToString();
        }
        Run($"CREATE DATABASE [{database}] COLLATE SQL_Latin1_General_CP1_CI_AS", inDatabase: false);
        try
        {
            Run($"EXEC('CREATE SCHEMA [{from}]'); EXEC('CREATE SCHEMA [{to}]'); EXEC('CREATE TYPE [{from}].[Code] FROM VARCHAR(10) NULL');");
            Run($"EXEC('CREATE FUNCTION [{from}].[fn_Ok] (@v INT) RETURNS BIT WITH SCHEMABINDING AS BEGIN RETURN CASE WHEN @v > 0 THEN 1 ELSE 0 END END');");
            Run($@"
CREATE TABLE [{from}].[Items] (
    [ItemID] INT NOT NULL CONSTRAINT [PK_Items] PRIMARY KEY,
    [Code] [XT796_C].[Code] NULL,
    [Qty] INT NOT NULL,
    CONSTRAINT [CK_Items_Qty] CHECK ([XT796_c].[fn_Ok]([Qty]) = 1));");
            Run($"EXEC('CREATE VIEW [{from}].[BigItems] AS SELECT [ItemID] FROM [XT796_C].[Items] WHERE [Qty] > 10');");

            var progressLog = Substitute.For<ILog>();
            var environment = Substitute.For<IEnvironment>();
            var config = BuildConfig("XT796_C", productPath, "TenantCaseProduct", new Dictionary<string, string>
            {
                ["Source:Database"] = database, ["ScriptTokens:MainDB"] = database,
                ["ShouldCast:Procedures"] = "false", ["ShouldCast:Views"] = "true",
                ["ShouldCast:Functions"] = "true", ["ShouldCast:UserDefinedTypes"] = "true"
            });
            lock (FactoryContainer.SharedLockObject)
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
                FactoryContainer.Register<IConfigurationRoot>(config);
                FactoryContainer.Register(environment);
                LogFactory.Register("ErrorLog", Substitute.For<ILog>());
                LogFactory.Register("ProgressLog", progressLog);
                try
                {
                    new SchemaTongs(Platform.SqlServer).CastTemplate();

                    var templatePath = Path.Join(productPath, "Templates", TemplateName);
                    var leftovers = Directory.GetFiles(templatePath, "*.*", SearchOption.AllDirectories)
                        .Where(f => !f.Contains(".json-schemas") && Path.GetFileName(f) != "Template.json"
                                    && File.ReadAllText(f).Contains(from, StringComparison.OrdinalIgnoreCase)).ToList();
                    Assert.That(leftovers, Is.Empty, $"no extracted file names {from}, in any case");

                    var templateJsonPath = Path.Join(templatePath, "Template.json");
                    var templateJson = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(templateJsonPath));
                    templateJson["SchemaIdentificationScript"] = $"SELECT '{to}'";
                    File.WriteAllText(templateJsonPath, templateJson.ToString());

                    config["SchemaPackagePath"] = productPath;
                    Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints("TenantCaseProduct");
                    progressLog.ClearReceivedCalls();
                    SchemaQuench.Program.Main(["SkipKindlingForge"]);
                    progressLog.DidNotReceive().Error(Arg.Any<string>());
                    environment.DidNotReceive().Exit(2);

                    Assert.Multiple(() =>
                    {
                        Assert.That(Read($@"
SELECT SCHEMA_NAME(ty.schema_id) FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
 WHERE c.[object_id] = OBJECT_ID('[{to}].[Items]') AND c.name = 'Code'"), Is.EqualTo(to), "the column's type is the tenant's own");
                        Assert.That(Read($@"
SELECT DISTINCT OBJECT_SCHEMA_NAME(d.referenced_id) FROM sys.sql_expression_dependencies d
 JOIN sys.check_constraints k ON k.[object_id] = d.referencing_id WHERE k.parent_object_id = OBJECT_ID('[{to}].[Items]')"),
                            Is.EqualTo(to), "the check constraint calls the tenant's own function");
                        Assert.That(Read($@"
SELECT DISTINCT OBJECT_SCHEMA_NAME(d.referenced_id) FROM sys.sql_expression_dependencies d
 WHERE d.referencing_id = OBJECT_ID('[{to}].[BigItems]')"), Is.EqualTo(to), "the view's body reads the tenant's own table");
                    });
                }
                finally
                {
                    FactoryContainer.Clear();
                    LogFactory.Clear();
                    try { Directory.Delete(productPath, recursive: true); } catch (IOException) { /* temp cleanup */ }
                }
            }
        }
        finally
        {
            Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(_connectionString, database);
        }
    }

    private void Exec(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ----- Setup helpers ---------------------------------------------------------------------

    private void CreateSourceDatabase()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE [{_integrationDb}] COLLATE {Schema.IntegrationTests.SqlServer.ForeignCollation.For(cmd)};";
        cmd.ExecuteNonQuery();

        conn.ChangeDatabase(_integrationDb);
        ForgeKindler.KindleTheForge(cmd, Platform.SqlServer);

        // Cross-schema reference targets in dbo.
        cmd.CommandText = @"
CREATE TABLE dbo.Countries (
    [CountryID] INT NOT NULL CONSTRAINT [PK_Countries] PRIMARY KEY,
    [Name] NVARCHAR(100) NOT NULL
);
CREATE TABLE dbo.GlobalAuditLog (
    [AuditID] INT IDENTITY(1,1) NOT NULL CONSTRAINT [PK_GlobalAuditLog] PRIMARY KEY,
    [Note] NVARCHAR(256) NOT NULL
);";
        cmd.ExecuteNonQuery();

        // Source schema with shape that exercises the round-trip property.
        cmd.CommandText = $@"
EXEC('CREATE SCHEMA [{SourceSchema}]');

CREATE TABLE [{SourceSchema}].[Customers] (
    [CustomerID] INT NOT NULL CONSTRAINT [PK_Customers] PRIMARY KEY,
    [Name] NVARCHAR(200) NOT NULL
);

CREATE TABLE [{SourceSchema}].[Orders] (
    [OrderID] INT NOT NULL CONSTRAINT [PK_Orders] PRIMARY KEY,
    [CustomerID] INT NOT NULL,
    [CountryID] INT NULL,
    CONSTRAINT [FK_Orders_Customers] FOREIGN KEY ([CustomerID])
        REFERENCES [{SourceSchema}].[Customers] ([CustomerID]),
    CONSTRAINT [FK_Orders_Countries] FOREIGN KEY ([CountryID])
        REFERENCES [dbo].[Countries] ([CountryID])
);";
        cmd.ExecuteNonQuery();

        // View that references the source schema (will round-trip through {{SchemaName}}).
        cmd.CommandText = $@"
CREATE VIEW [{SourceSchema}].[CustomerOrders]
AS
SELECT c.[CustomerID], c.[Name], o.[OrderID]
  FROM [{SourceSchema}].[Customers] c
  INNER JOIN [{SourceSchema}].[Orders] o ON o.[CustomerID] = c.[CustomerID];";
        cmd.ExecuteNonQuery();

        // #272: a view using the SSMS view-designer MIXED-bracket form — bracketed schema,
        // BARE object ([tenant_seed].Customers) — which the old same-wrapper rewriter missed.
        cmd.CommandText = $@"
CREATE VIEW [{SourceSchema}].[MixedRefView]
AS
SELECT c.[CustomerID], c.[Name]
  FROM [{SourceSchema}].Customers c;";
        cmd.ExecuteNonQuery();

        // Procedure referencing BOTH source schema AND a cross-schema dbo object.
        cmd.CommandText = $@"
CREATE PROCEDURE [{SourceSchema}].[GetCustomerOrders] @customerId INT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO [dbo].[GlobalAuditLog] ([Note]) VALUES ('GetCustomerOrders called');
    SELECT c.[CustomerID], c.[Name], o.[OrderID]
      FROM [{SourceSchema}].[Customers] c
      INNER JOIN [{SourceSchema}].[Orders] o ON o.[CustomerID] = c.[CustomerID]
      WHERE c.[CustomerID] = @customerId;
END;";
        cmd.ExecuteNonQuery();

        conn.Close();
    }

    private void DropAndRecreateTenantSchema()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 0;

        // Drop everything in the tenant_seed schema in dependency-safe order: FKs first
        // (including cross-schema inbound FKs would matter, but our schema has no inbound FKs),
        // then procs, views, tables, then the schema. Also clear ProductOwnership / migration
        // tracking so the second deploy treats the schema as virgin (parity with SchemaQuench
        // round-trip tests).
        cmd.CommandText = $@"
DECLARE @sql NVARCHAR(MAX) = N'';
SELECT @sql = @sql + 'ALTER TABLE [' + s.name + '].[' + t.name + '] DROP CONSTRAINT [' + fk.name + '];' + CHAR(10)
  FROM sys.foreign_keys fk
  INNER JOIN sys.tables t ON fk.parent_object_id = t.object_id
  INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
  WHERE s.name = '{SourceSchema}';
SELECT @sql = @sql + 'DROP PROCEDURE [' + s.name + '].[' + o.name + '];' + CHAR(10)
  FROM sys.objects o
  INNER JOIN sys.schemas s ON o.schema_id = s.schema_id
  WHERE s.name = '{SourceSchema}' AND o.type = 'P';
SELECT @sql = @sql + 'DROP VIEW [' + s.name + '].[' + v.name + '];' + CHAR(10)
  FROM sys.views v
  INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
  WHERE s.name = '{SourceSchema}';
SELECT @sql = @sql + 'DROP TABLE [' + s.name + '].[' + t.name + '];' + CHAR(10)
  FROM sys.tables t
  INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
  WHERE s.name = '{SourceSchema}';
IF @sql <> '' EXEC sp_executesql @sql;
IF SCHEMA_ID('{SourceSchema}') IS NOT NULL EXEC('DROP SCHEMA [{SourceSchema}]');
EXEC('CREATE SCHEMA [{SourceSchema}]');
IF OBJECT_ID('SchemaSmith.CompletedMigrationScripts', 'U') IS NOT NULL
    DELETE FROM SchemaSmith.CompletedMigrationScripts WHERE ProductName = '{ProductName}';
IF OBJECT_ID('SchemaSmith.ProductOwnership', 'U') IS NOT NULL
    DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName = '{ProductName}';";
        cmd.ExecuteNonQuery();

        conn.Close();
    }

    private void DropTestDatabase()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, _integrationDb);
        conn.Close();
    }

    private IConfigurationRoot BuildConfig(string sourceSchema = SourceSchema, string productPath = null, string productName = ProductName,
        IReadOnlyDictionary<string, string> overrides = null)
    {
        var rootConfig = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var connProps = ConnectionString.ReadProperties(rootConfig, "SqlServer:ConnectionProperties");

        // Start from an empty in-memory config so the SchemaTongs and SchemaQuench passes do
        // not pick up settings from prior fixtures in the same process. Map SqlServer:* values
        // explicitly onto Source:* and Target:* so both tools find what they need.
        var values = new Dictionary<string, string>
        {
            ["Source:Server"] = rootConfig["SqlServer:Server"],
            ["Source:Port"] = rootConfig["SqlServer:Port"],
            ["Source:User"] = rootConfig["SqlServer:User"],
            ["Source:Password"] = rootConfig["SqlServer:Password"],
            ["Source:Database"] = _integrationDb,
            ["Target:Server"] = rootConfig["SqlServer:Server"],
            ["Target:Port"] = rootConfig["SqlServer:Port"],
            ["Target:User"] = rootConfig["SqlServer:User"],
            ["Target:Password"] = rootConfig["SqlServer:Password"],
            ["ScriptTokens:MainDB"] = _integrationDb,
            ["Product:Path"] = productPath ?? _tempProductPath,
            ["Product:Name"] = productName,
            ["Template:Name"] = TemplateName,
            ["Source:Schema"] = sourceSchema,
            // Cast everything that the round-trip needs, suppress what's irrelevant.
            ["ShouldCast:Tables"] = "true",
            ["ShouldCast:Views"] = "true",
            ["ShouldCast:Procedures"] = "true",
            ["ShouldCast:Functions"] = "false",
            ["ShouldCast:UserDefinedTypes"] = "false",
            ["ShouldCast:TableTriggers"] = "false",
            ["ShouldCast:Catalogs"] = "false",
            ["ShouldCast:StopLists"] = "false",
            ["ShouldCast:DDLTriggers"] = "false",
            ["ShouldCast:XMLSchemaCollections"] = "false",
            ["ShouldCast:IndexedViews"] = "false",
            ["ShouldCast:Schemas"] = "false",
            ["ShouldCast:ValidateScripts"] = "false"
        };
        foreach (var prop in connProps)
        {
            values[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
            values[$"Target:ConnectionProperties:{prop.Key}"] = prop.Value;
        }
        foreach (var (key, value) in overrides ?? new Dictionary<string, string>())
            values[key] = value;

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static string GenerateUniqueDBName(string prefix)
    {
        var uniqueSegment = Guid.NewGuid().ToString().Replace("-", "_").Substring(0, 8);
        return $"{prefix}_Test_{DateTime.Now:yyyyMMdd_HHmmss}_{uniqueSegment}";
    }

    // ----- Assertion helpers -----------------------------------------------------------------

    private void AssertTableExists(string schema, string tableName)
    {
        var count = ScalarCount(
            $"SELECT COUNT(*) FROM sys.tables t INNER JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE s.name = '{schema}' AND t.name = '{tableName}'");
        Assert.That(count, Is.EqualTo(1), $"Expected [{schema}].[{tableName}] to exist after re-deploy.");
    }

    private int ScalarCount(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var result = cmd.ExecuteScalar();
        conn.Close();
        return Convert.ToInt32(result);
    }

    private string ScalarString(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var result = cmd.ExecuteScalar();
        conn.Close();
        return result?.ToString();
    }

    private List<string> QueryRows(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader[0]?.ToString());
        conn.Close();
        return rows;
    }
}
