// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using NSubstitute;
using Schema.Domain;
using Schema.Isolators;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Validation.Checks;

/// <summary>
/// Slice 2.3: text-level {{Token}} lint over the RAW package files, not the loaded domain model —
/// Template.Load resolves known tokens IN PLACE during load (Table.
/// ResolveScriptTokensInTableComponentScripts etc.), so a post-load scan can no longer see
/// definitions vs. references. Uses IFile/IDirectory isolator mocks to present a fake package
/// tree (no real disk, no DB), matching the convention Schema.UnitTests already uses for
/// Template.Load token-resolution tests.
/// </summary>
[TestFixture]
public class TokenCheckTests
{
    private const string PackagePath = @"C:\pkg";

    private IFile _mockFile;
    private IDirectory _mockDirectory;

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        _mockFile = Substitute.For<IFile>();
        _mockDirectory = Substitute.For<IDirectory>();
        FactoryContainer.Register(_mockFile);
        FactoryContainer.Register(_mockDirectory);

        _mockDirectory.Exists(PackagePath).Returns(true);
        _mockDirectory.GetFiles(PackagePath, "*.sql", SearchOption.AllDirectories).Returns(System.Array.Empty<string>());
        _mockDirectory.GetFiles(PackagePath, "*.json", SearchOption.AllDirectories).Returns(System.Array.Empty<string>());
    }

    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    private static Product Product() => new() { Name = "Acme", Platform = Platform.SqlServer };

    private static ValidationContext Context() => new(Product(), new List<Template>(), PackagePath);

    private void SqlFiles(params string[] files) =>
        _mockDirectory.GetFiles(PackagePath, "*.sql", SearchOption.AllDirectories).Returns(files);

    private void JsonFiles(params string[] files) =>
        _mockDirectory.GetFiles(PackagePath, "*.json", SearchOption.AllDirectories).Returns(files);

    private void FileContent(string path, string content)
    {
        _mockFile.Exists(path).Returns(true);
        _mockFile.ReadAllText(path).Returns(content);
    }

    [Test]
    public void UndefinedTokenInColumnDefault_IsError()
    {
        var tableFile = Path.Combine(PackagePath, "Templates", "Main", "Tables", "Customer.json");
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""Default"": ""{{Nope}}"" } ] }");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Code, Is.EqualTo("SS-TOK-001"));
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
        Assert.That(findings[0].Category, Is.EqualTo("Token"));
        Assert.That(findings[0].Location, Is.EqualTo(tableFile));
    }

    // {{SchemaName}} has a value only on a schema template's iterations; anywhere else the deploy runs it as literal text.
    [TestCase(null, null, 1)]
    [TestCase("SELECT name FROM sys.schemas", null, 0)]
    [TestCase(null, "SchemaName", 0)]
    public void SchemaName_OutsideASchemaTemplate_IsError(string schemaIdentificationScript, string declaredToken, int expected)
    {
        var templateFile = Path.Join(PackagePath, "Templates", "Main", "Template.json");
        var script = Path.Join(PackagePath, "Templates", "Main", "Procedures", "p.sql");
        SqlFiles(script);
        FileContent(script, "SELECT '{{SchemaName}}';");
        if (declaredToken != null)
        {
            JsonFiles(templateFile);
            FileContent(templateFile, $$"""{ "Name": "Main", "ScriptTokens": { "{{declaredToken}}": "sales" } }""");
        }
        var template = new Template { Name = "Main", FilePath = templateFile, SchemaIdentificationScript = schemaIdentificationScript };

        var findings = new TokenCheck().Run(new ValidationContext(Product(), new List<Template> { template }, PackagePath))
            .Where(f => f.Code == "SS-TOK-001").ToList();

        Assert.That(findings, Has.Count.EqualTo(expected));
        if (expected == 1)
            Assert.That(findings[0].Message, Does.Contain("{{SchemaName}}").And.Contain("Main").And.Contain("SchemaIdentificationScript"));
    }

    // SS-TOK-009: an object token has a value only once a template's objects are loaded, so a product-level script is sent
    // the tag itself. A template's script gets the object.
    [Test]
    public void AnObjectTokenInAProductLevelScript_IsAWarning_NamingTheTokenAndWhereItIsUsed()
    {
        var productFile = Path.Join(PackagePath, "Product.json");
        var productScript = Path.Join(PackagePath, "After Product", "audit.sql");
        var clean = Path.Join(PackagePath, "After Product", "clean.sql");
        var templateScript = Path.Join(PackagePath, "Templates", "Main", "Procedures", "p.sql");
        JsonFiles(productFile);
        SqlFiles(productScript, clean, templateScript);
        FileContent(productFile, "{ \"Name\": \"Acme\", \"ScriptTokens\": { \"OrdersTable\": \"<*SpecificTable*>dbo.Orders\", \"OrdersView\": \"<*specificindexedviewxml*>dbo.v\", \"Plain\": \"1\" }, \"VersionStampScript\": \"SELECT '{{OrdersView}}'\" }");
        FileContent(productScript, "SELECT '{{orderstable}}', {{Plain}}");
        FileContent(clean, "SELECT {{Plain}}");
        FileContent(templateScript, "SELECT '{{OrdersTable}}'");
        var product = Product();
        product.FilePath = productFile;
        product.ScriptTokens = new Dictionary<string, string> { ["OrdersTable"] = "<*SpecificTable*>dbo.Orders", ["OrdersView"] = "<*specificindexedviewxml*>dbo.v", ["Plain"] = "1" };
        var folder = new ProductFolder { FolderPath = "After Product" };
        folder.Scripts.Add(new SqlScript { Name = "audit.sql", FilePath = productScript });
        folder.Scripts.Add(new SqlScript { Name = "clean.sql", FilePath = clean });
        product.ScriptFolders = [folder];

        var findings = new TokenCheck().Run(new ValidationContext(product, new List<Template>(), PackagePath)).Where(f => f.Code == "SS-TOK-009").ToList();

        Assert.That(findings.Select(f => (f.Severity, f.Location)), Is.EqualTo(new[] { (Severity.Warning, productScript), (Severity.Warning, productFile) }));
        Assert.Multiple(() =>
        {
            Assert.That(findings[0].Message, Does.Contain("'{{OrdersTable}}'").And.Contain("<*SpecificTable*>dbo.Orders").And.Contain("template"));
            Assert.That(findings[1].Message, Does.StartWith("VersionStampScript uses '{{OrdersView}}'"));
        });
    }

    // SS-TOK-005: a tenant whose name needs quoting is found only where {{SchemaName}} is quoted as a name. A token inside a
    // string, a comment or a quoted name is not flagged; one that names an object bare is, once per file.
    [TestCase(Platform.PostgreSQL, "CREATE FUNCTION \"{{SchemaName}}\".f() RETURNS int LANGUAGE sql AS $$ SELECT count(*) FROM \"{{SchemaName}}\".t $$;", false)]
    [TestCase(Platform.PostgreSQL, "SELECT '{{SchemaName}}'; -- {{SchemaName}}.t\n/* {{SchemaName}}.u */ SELECT 1 FROM \"x_{{SchemaName}}\".t", false)]
    [TestCase(Platform.PostgreSQL, "SELECT E'it\\'s', '{{SchemaName}}';", false)]
    [TestCase(Platform.PostgreSQL, "DO $$ BEGIN RAISE NOTICE $m$ tenant {{SchemaName}}.t $m$; END $$;", false)]
    [TestCase(Platform.PostgreSQL, "DO $$ BEGIN RAISE NOTICE $m$ hello $m$; DELETE FROM {{SchemaName}}.t; END $$;", true)]
    [TestCase(Platform.PostgreSQL, "CREATE FUNCTION f() RETURNS int LANGUAGE sql AS -- the body\n$fn$ SELECT count(*) FROM {{SchemaName}}.t $fn$;", true)]
    [TestCase(Platform.PostgreSQL, "SELECT 'costs $$5'; UPDATE {{SchemaName}}.t SET a = 1; -- $$", true)]
    [TestCase(Platform.PostgreSQL, "SELECT CASE WHEN a THEN 1 ELSE'C:\\' END; UPDATE {{SchemaName}}.t SET a = 'x';", true)]
    [TestCase(Platform.PostgreSQL, "SELECT 1;\nUPDATE {{SchemaName}}.t SET a = 1;", true)]
    [TestCase(Platform.PostgreSQL, "CREATE FUNCTION \"{{SchemaName}}\".f() RETURNS int LANGUAGE sql AS $$ SELECT count(*) FROM {{SchemaName}}.t $$;", true)]
    [TestCase(Platform.PostgreSQL, "CREATE TABLE {{SchemaName}}_audit (id int);", true)]
    [TestCase(Platform.SqlServer, "UPDATE [{{SchemaName}}].[t] SET a = 1; SELECT N'{{SchemaName}}';", false)]
    [TestCase(Platform.SqlServer, "-- {{SchemaName}}.t\n/* {{SchemaName}}.u */ SELECT 1 FROM [x_{{SchemaName}}].[t] WHERE n = N'it''s {{SchemaName}}'", false)]
    [TestCase(Platform.SqlServer, "CREATE VIEW {{SchemaName}}.v AS SELECT 1 AS x", true)]
    [TestCase(Platform.MySQL, "UPDATE {{SchemaName}}.t SET a = 1;", false)]
    public void BareSchemaNameInAScript_IsAWarning(Platform platform, string script, bool expected)
    {
        var templateFile = Path.Join(PackagePath, "Templates", "Tenant", "Template.json");
        var file = Path.Join(PackagePath, "Templates", "Tenant", "Procedures", "p.sql");
        SqlFiles(file);
        FileContent(file, script);
        var template = new Template { Name = "Tenant", FilePath = templateFile, SchemaIdentificationScript = "SELECT 1" };
        var product = new Product { Name = "Acme", Platform = platform };

        var findings = new TokenCheck().Run(new ValidationContext(product, new List<Template> { template }, PackagePath))
            .Where(f => f.Code == "SS-TOK-005").ToList();

        Assert.That(findings, Has.Count.EqualTo(expected ? 1 : 0));
        if (!expected) return;
        Assert.That((findings[0].Severity, findings[0].Location), Is.EqualTo((Severity.Warning, file)));
        Assert.That(findings[0].Message, Does.Contain(platform == Platform.PostgreSQL ? "\"{{SchemaName}}\"" : "[{{SchemaName}}]").And.Contain("Line "));
    }

    [Test]
    public void BareSchemaName_IsReportedOncePerFile_AtItsFirstLine()
    {
        var templateFile = Path.Join(PackagePath, "Templates", "Tenant", "Template.json");
        var file = Path.Join(PackagePath, "Templates", "Tenant", "Procedures", "p.sql");
        var productScript = Path.Join(PackagePath, "Before Product", "seed.sql");
        SqlFiles(file, productScript);
        FileContent(file, "-- header\nSELECT '{{SchemaName}}';\nUPDATE {{SchemaName}}.t SET a = 1;\nDELETE FROM {{SchemaName}}.u;");
        FileContent(productScript, "UPDATE {{SchemaName}}.t SET a = 1;");
        var template = new Template { Name = "Tenant", FilePath = templateFile, SchemaIdentificationScript = "SELECT 1" };

        var findings = new TokenCheck().Run(new ValidationContext(new Product { Name = "Acme", Platform = Platform.PostgreSQL },
            new List<Template> { template }, PackagePath)).Where(f => f.Code == "SS-TOK-005").ToList();

        Assert.That(findings.Select(f => f.Location), Is.EqualTo(new[] { file }), "once for the template's file, not for a product-level script");
        Assert.That(findings[0].Message, Does.StartWith("Line 3:"));
    }

    [Test]
    public void BareSchemaNameInARegularTemplate_IsLeftToTheUndefinedTokenError()
    {
        var templateFile = Path.Join(PackagePath, "Templates", "Main", "Template.json");
        var file = Path.Join(PackagePath, "Templates", "Main", "Procedures", "p.sql");
        SqlFiles(file);
        FileContent(file, "UPDATE {{SchemaName}}.t SET a = 1;");
        var template = new Template { Name = "Main", FilePath = templateFile };

        var codes = new TokenCheck().Run(new ValidationContext(new Product { Name = "Acme", Platform = Platform.PostgreSQL },
            new List<Template> { template }, PackagePath)).Select(f => f.Code).ToList();

        Assert.That(codes, Does.Contain("SS-TOK-001").And.Not.Contain("SS-TOK-005"));
    }

    [Test]
    public void UndefinedTokenInDataDeliveryShouldApplyExpression_IsError()
    {
        // Locks existing coverage: TokenCheck's raw-text pass scans every .json file under the
        // package, including table files — so a {{token}} inside a DataDelivery gate is already
        // caught, same as any other JSON field. Guards against a future TokenCheck folder-handling
        // refactor silently dropping DataDelivery gates from the scan.
        var tableFile = Path.Join(PackagePath, "Templates", "Main", "Tables", "Customer.json");
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [], ""DataDelivery"": { ""ContentFile"": ""Customer.tabledata"", ""ShouldApplyExpression"": ""{{NotARealToken}}"" } }");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Code, Is.EqualTo("SS-TOK-001"));
        Assert.That(findings[0].Message, Does.Contain("NotARealToken"));
        Assert.That(findings[0].Location, Is.EqualTo(tableFile));
    }

    [Test]
    public void DefinedProductScriptToken_Referenced_NoFinding()
    {
        var productFile = Path.Combine(PackagePath, "Product.json");
        var scriptFile = Path.Combine(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        JsonFiles(productFile);
        SqlFiles(scriptFile);
        FileContent(productFile, @"{ ""Name"": ""Acme"", ""ScriptTokens"": { ""Env"": ""prod"" } }");
        FileContent(scriptFile, "SELECT '{{Env}}'");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void MalformedToken_UnmatchedBraces_IsError()
    {
        var scriptFile = Path.Combine(PackagePath, "Templates", "Main", "Before Scripts", "Bad.sql");
        SqlFiles(scriptFile);
        FileContent(scriptFile, "SELECT '{{Foo'");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Code, Is.EqualTo("SS-TOK-002"));
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
        Assert.That(findings[0].Location, Is.EqualTo(scriptFile));
    }

    [Test]
    public void UnusedDefinedToken_IsWarning()
    {
        var productFile = Path.Combine(PackagePath, "Product.json");
        JsonFiles(productFile);
        FileContent(productFile, @"{ ""Name"": ""Acme"", ""ScriptTokens"": { ""Unused"": ""x"" } }");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Code, Is.EqualTo("SS-TOK-003"));
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Warning));
    }

    // A defined token whose NAME the resolver accepts but TokenIdentifierPattern rejects must count as
    // referenced. The deploy substitutes {{My Token}} -- TokenHelper.GetTokensFromString takes any {{...}} under
    // 100 characters with no newline -- so reporting it "never referenced" (SS-TOK-003) is a false warning on a
    // package that works. The identifier filter exists ONLY to keep text that merely looks like a token (a
    // PostgreSQL array literal) out of UNDEFINED detection; its own comment says so. It was also narrowing the
    // REFERENCE set, which is the defect.
    [TestCase("My Token", TestName = "ReferencedToken_WithASpace_IsNotReportedUnused")]
    [TestCase("my-token", TestName = "ReferencedToken_WithAHyphen_IsNotReportedUnused")]
    [TestCase("[Region]", TestName = "ReferencedToken_WithBrackets_IsNotReportedUnused")]
    [TestCase("2ndPass", TestName = "ReferencedToken_WithALeadingDigit_IsNotReportedUnused")]
    public void ReferencedToken_OutsideTheIdentifierPattern_IsNotReportedUnused(string name)
    {
        var productFile = Path.Join(PackagePath, "Product.json");
        var scriptFile = Path.Join(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        JsonFiles(productFile);
        SqlFiles(scriptFile);
        FileContent(productFile, @"{ ""Name"": ""Acme"", ""ScriptTokens"": { """ + name + @""": ""x"" } }");
        FileContent(scriptFile, "SELECT '{{" + name + "}}'");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings.Select(f => f.Code), Does.Not.Contain("SS-TOK-003"),
            $"'{name}' is referenced as {{{{{name}}}}} and the deploy substitutes it, so it is not unused");
        Assert.That(findings, Is.Empty, "a defined, referenced token is not a finding of any kind");
    }

    // The same name DEFINED but genuinely NOT referenced must still warn -- the fix widens what counts as a
    // reference, it must not silence the check.
    [Test]
    public void UnreferencedToken_OutsideTheIdentifierPattern_IsStillReportedUnused()
    {
        var productFile = Path.Join(PackagePath, "Product.json");
        JsonFiles(productFile);
        FileContent(productFile, @"{ ""Name"": ""Acme"", ""ScriptTokens"": { ""My Token"": ""x"" } }");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings.Select(f => f.Code), Does.Contain("SS-TOK-003"));
    }


    [Test]
    public void SchemaNameToken_NotFlagged()
    {
        var scriptFile = Path.Combine(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        SqlFiles(scriptFile);
        FileContent(scriptFile, "SELECT '{{SchemaName}}'");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void BuiltInProductNameToken_NotFlagged()
    {
        var scriptFile = Path.Combine(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        SqlFiles(scriptFile);
        FileContent(scriptFile, "SELECT '{{ProductName}}'");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void BuiltInModelPayloadXmlTwins_NotFlagged()
    {
        // A2: {{TableXml}} / {{MaterializedViewXml}} / {{IndexedViewXml}} are automatic tokens
        // (XML twins of the *Schema tokens) added at template load, so --Validate must recognise them.
        var scriptFile = Path.Combine(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        SqlFiles(scriptFile);
        FileContent(scriptFile, "SELECT '{{TableXml}}', '{{MaterializedViewXml}}', '{{IndexedViewXml}}'");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void BuiltInVersionAndCompatTokens_NotFlagged()
    {
        // A1: {{ServerMajorVersion}} / {{CompatibilityLevel}} are context tokens resolved per-target
        // in Phase B (post-connection), so --Validate must recognise them as defined.
        var scriptFile = Path.Combine(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        SqlFiles(scriptFile);
        FileContent(scriptFile, "SELECT {{ServerMajorVersion}}, {{CompatibilityLevel}}");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void CleanPackage_NoFindings()
    {
        var productFile = Path.Combine(PackagePath, "Product.json");
        var scriptFile = Path.Combine(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        var tableFile = Path.Combine(PackagePath, "Templates", "Main", "Tables", "Customer.json");
        JsonFiles(productFile, tableFile);
        SqlFiles(scriptFile);
        FileContent(productFile, @"{ ""Name"": ""Acme"", ""ScriptTokens"": { ""Env"": ""prod"" } }");
        FileContent(scriptFile, "SELECT '{{Env}}', '{{ProductName}}', '{{SchemaName}}'");
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"" } ] }");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    // ---- Extra coverage beyond the brief's mandatory list ----

    // The deploy reads keys in any case, so a token declared under scripttokens is defined.
    [Test]
    public void TokensDeclaredUnderAKeyInAnotherCase_AreDefined()
    {
        var product = Path.Join(PackagePath, "Product.json");
        var tableFile = Path.Join(PackagePath, "Templates", "Main", "Tables", "Customer.json");
        var scriptFile = Path.Join(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        JsonFiles(product, tableFile);
        SqlFiles(scriptFile);
        FileContent(product, @"{ ""Name"": ""Acme"", ""scripttokens"": { ""Env"": ""dev"" } }");
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [], ""extensions"": { ""Classification"": ""PII"" } }");
        FileContent(scriptFile, "SELECT '{{Env}}', '{{Table.Classification}}'");

        Assert.That(new TokenCheck().Run(Context()).Select(f => $"{f.Code} {f.Message}"), Is.Empty);
    }

    [Test]
    public void ExtensionsDerivedToken_ReferencedBareOrPrefixed_NotFlagged()
    {
        // Safety valve: Table.GetCustomTokens' prefixing ("Table."/"MaterializedView."/
        // "IndexedView.") depends on which object owns the Extensions block — this raw-text
        // check can't fully re-derive that, so both bare and every known-prefix form of an
        // Extensions-derived name must be treated as defined.
        var tableFile = Path.Combine(PackagePath, "Templates", "Main", "Tables", "Customer.json");
        var scriptFile = Path.Combine(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        JsonFiles(tableFile);
        SqlFiles(scriptFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [], ""Extensions"": { ""Classification"": ""PII"" } }");
        FileContent(scriptFile, "SELECT '{{Classification}}', '{{Table.Classification}}'");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void JsonSchemasDirectory_FilesExcludedFromScan()
    {
        var schemaFile = Path.Combine(PackagePath, ".json-schemas", "tables.sqlserver.schema");
        JsonFiles(schemaFile);
        FileContent(schemaFile, @"{ ""Description"": ""{{WhateverUndefinedToken}}"" }");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    // ---- Regression: #326 — a table named "Product" (MySQL-style file layout: no schema
    // prefix, so the table file is just Tables/Product.json) must not have its ScriptTokens
    // treated as product/template-level manifest tokens, purely on directory context. ----

    [Test]
    public void ScriptTokensInTableNamedProduct_NotRegisteredAsManifestTokens()
    {
        var tableFile = Path.Join(PackagePath, "Templates", "Main", "Tables", "Product.json");
        var scriptFile = Path.Join(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        JsonFiles(tableFile);
        SqlFiles(scriptFile);
        FileContent(tableFile, @"{ ""Name"": ""Product"", ""Columns"": [], ""ScriptTokens"": { ""TableLevelToken"": ""x"" } }");
        FileContent(scriptFile, "SELECT '{{TableLevelToken}}'");

        var findings = new TokenCheck().Run(Context()).ToList();

        // If Tables/Product.json's ScriptTokens were wrongly registered as manifest-level (the
        // bug), "TableLevelToken" would be considered defined and this reference would slip by
        // undetected instead of being flagged as undefined.
        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Code, Is.EqualTo("SS-TOK-001"));
        Assert.That(findings[0].Message, Does.Contain("TableLevelToken"));
    }

    // ---- Demo-QA-sweep false positives (repo_path/BranchName + Postgres xpath array literals) ----

    [Test]
    public void RepoPathToken_NotFlagged()
    {
        // Product.BranchNameFile defaults to "{{repo_path}}/.git/HEAD" (Schema/Domain/Product.cs:35) —
        // present verbatim in real demo Product.json files.
        var productFile = Path.Combine(PackagePath, "Product.json");
        JsonFiles(productFile);
        FileContent(productFile, @"{ ""Name"": ""Acme"", ""BranchNameFile"": ""{{repo_path}}/.git/HEAD"" }");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void BranchNameToken_NotFlagged()
    {
        var scriptFile = Path.Combine(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        SqlFiles(scriptFile);
        FileContent(scriptFile, "SELECT '{{BranchName}}'");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    // Template.cs adds a JSON token for each declared-object collection; --Validate knew only the table, materialized
    // view and indexed view ones, so a script using one of these failed SS-TOK-001 though it resolves at deploy.
    [TestCase("EventSchema")]
    [TestCase("DomainTypeSchema")]
    [TestCase("EnumTypeSchema")]
    [TestCase("SequenceSchema")]
    public void DeclaredObjectSchemaToken_NotFlagged(string token)
    {
        var scriptFile = Path.Join(PackagePath, "Templates", "Main", "Before Scripts", "Init.sql");
        SqlFiles(scriptFile);
        FileContent(scriptFile, "SELECT '{{" + token + "}}'");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void PostgresXpathArrayLiteral_NotFlagged()
    {
        // Legitimate Postgres 2-D text-array literal syntax, not a token reference — the raw
        // "{{...}}" scan misreads it because the extracted content isn't a valid identifier.
        var scriptFile = Path.Combine(PackagePath, "Templates", "Main", "Before Scripts", "Xpath.sql");
        SqlFiles(scriptFile);
        FileContent(scriptFile, "SELECT xpath('//ns', doc, '{{ns,http://schemas.example.com/ns}}'::text[])");

        var findings = new TokenCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }
}
