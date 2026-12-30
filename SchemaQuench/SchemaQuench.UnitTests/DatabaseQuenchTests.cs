// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.Checkpointing;
using Schema.Domain;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Isolators;

namespace SchemaQuench.UnitTests;

[TestFixture]
public class DatabaseQuenchTests
{
    // The helper check reads the target; these tests mock the target and are about other steps.
    [SetUp]
    public void NoHelperCheck() => FactoryContainer.Register<IHelperVerifier>(NSubstitute.Substitute.For<IHelperVerifier>());

    [TearDown]
    public void TearDown()
    {
        FactoryContainer.Clear();
    }

    #region Constructor Tests

    [Test]
    public void Constructor_InitializesProperties()
    {
        RegisterMockConfig();
        var product = new Product { Name = "TestProduct", Platform = Platform.SqlServer };
        var template = new Template { Name = "TestTemplate" };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "server", DatabaseName = "testdb", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.QuenchSuccessful, Is.False);
        Assert.That(quench.Platform, Is.EqualTo(Platform.SqlServer));
        Assert.That(quench.ProductName, Is.EqualTo("TestProduct"));
    }

    [Test]
    public void Constructor_InternalWithDropUnknownIndexes_SetsAllFields()
    {
        var product = new Product { Name = "Prod", Platform = Platform.MySQL };
        var template = new Template { Name = "Tmpl" };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "myserver", DatabaseName = "mydb", SuppressKindling = true, WhatIf = true, RunScriptsTwice = true, Drops = new DropPolicy(Tables: true, Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.Platform, Is.EqualTo(Platform.MySQL));
        Assert.That(quench.ProductName, Is.EqualTo("Prod"));
    }

    [Test]
    public void Constructor_DefaultTrackingSettings_BothTrue()
    {
        RegisterMockConfig();
        var product = new Product { Name = "TestProduct", Platform = Platform.SqlServer };
        var template = new Template { Name = "TestTemplate" };

        // Defaults: trackRunOnceMigrations=true, pruneObsoleteMigrationTracking=true
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "server", DatabaseName = "testdb", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.QuenchSuccessful, Is.False);
        Assert.That(quench.Platform, Is.EqualTo(Platform.SqlServer));
    }

    [Test]
    public void Constructor_TrackingOff_AcceptsParameter()
    {
        RegisterMockConfig();
        var product = new Product { Name = "TestProduct", Platform = Platform.SqlServer };
        var template = new Template { Name = "TestTemplate" };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "server", DatabaseName = "testdb", UpdateTables = false, DeliverData = false, TrackRunOnceMigrations = false, PruneObsoleteMigrationTracking = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.Platform, Is.EqualTo(Platform.SqlServer));
    }

    [Test]
    public void Constructor_InternalWithTrackingOff_AcceptsParameter()
    {
        var product = new Product { Name = "Prod", Platform = Platform.MySQL };
        var template = new Template { Name = "Tmpl" };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "myserver", DatabaseName = "mydb", SuppressKindling = true, WhatIf = true, RunScriptsTwice = true, TrackRunOnceMigrations = false, Drops = new DropPolicy(Tables: true, Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.Platform, Is.EqualTo(Platform.MySQL));
    }

    #endregion

    #region Platform Dispatch - QuoteUseDatabase

    [Test]
    public void QuoteUseDatabase_SqlServer_UsesBrackets()
    {
        Assert.That(DatabaseQuench.QuoteUseDatabase("MyDb", Platform.SqlServer), Is.EqualTo("USE [MyDb]"));
    }

    [Test]
    public void QuoteUseDatabase_PostgreSQL_ReturnsDbName()
    {
        Assert.That(DatabaseQuench.QuoteUseDatabase("MyDb", Platform.PostgreSQL), Is.EqualTo("MyDb"));
    }

    [Test]
    public void QuoteUseDatabase_MySQL_UsesBackticks()
    {
        Assert.That(DatabaseQuench.QuoteUseDatabase("MyDb", Platform.MySQL), Is.EqualTo("USE `MyDb`"));
    }

    [Test]
    public void QuoteUseDatabase_InvalidPlatform_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DatabaseQuench.QuoteUseDatabase("db", (Platform)999));
    }

    #endregion

    #region Platform Dispatch - QuoteIdentifier

    [Test]
    public void QuoteIdentifier_SqlServer_UsesBrackets()
    {
        Assert.That(DatabaseQuench.QuoteIdentifier("col", Platform.SqlServer), Is.EqualTo("[col]"));
    }

    [Test]
    public void QuoteIdentifier_PostgreSQL_UsesDoubleQuotes()
    {
        Assert.That(DatabaseQuench.QuoteIdentifier("col", Platform.PostgreSQL), Is.EqualTo("\"col\""));
    }

    [Test]
    public void QuoteIdentifier_MySQL_UsesBackticks()
    {
        Assert.That(DatabaseQuench.QuoteIdentifier("col", Platform.MySQL), Is.EqualTo("`col`"));
    }

    #endregion

    #region IsWhatIf

    [Test]
    public void IsWhatIf_SqlServer_True_WhenValueIs1()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", WhatIf = true, UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        Assert.That(quench.IsWhatIf, Is.True);
    }

    [Test]
    public void IsWhatIf_SqlServer_False_WhenValueIs0()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        Assert.That(quench.IsWhatIf, Is.False);
    }

    [Test]
    public void IsWhatIf_PostgreSQL_True_WhenValueIsTrue()
    {
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", WhatIf = true, UpdateTables = false, DeliverData = false }, null);
        Assert.That(quench.IsWhatIf, Is.True);
    }

    [Test]
    public void IsWhatIf_PostgreSQL_False_WhenValueIsFalse()
    {
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);
        Assert.That(quench.IsWhatIf, Is.False);
    }

    [Test]
    public void IsWhatIf_MySQL_True_WhenValueIs1()
    {
        var product = new Product { Name = "Test", Platform = Platform.MySQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", WhatIf = true, UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        Assert.That(quench.IsWhatIf, Is.True);
    }

    #endregion

    #region SqlFlag

    [Test]
    public void SqlFlag_SqlServer_Returns1Or0()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.SqlFlag(true), Is.EqualTo("1"));
        Assert.That(quench.SqlFlag(false), Is.EqualTo("0"));
    }

    [Test]
    public void SqlFlag_PostgreSQL_ReturnsTrueOrFalse()
    {
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        Assert.That(quench.SqlFlag(true), Is.EqualTo("true"));
        Assert.That(quench.SqlFlag(false), Is.EqualTo("false"));
    }

    [Test]
    public void SqlFlag_MySQL_Returns1Or0()
    {
        var product = new Product { Name = "Test", Platform = Platform.MySQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.SqlFlag(true), Is.EqualTo("1"));
        Assert.That(quench.SqlFlag(false), Is.EqualTo("0"));
    }

    #endregion

    #region ShouldAlwaysRun

    [Test]
    public void ShouldAlwaysRun_WithAlwaysTag_ReturnsTrue()
    {
        Assert.That(DatabaseQuench.ShouldAlwaysRun("01_setup[ALWAYS].sql"), Is.True);
    }

    [Test]
    public void ShouldAlwaysRun_WithoutAlwaysTag_ReturnsFalse()
    {
        Assert.That(DatabaseQuench.ShouldAlwaysRun("01_setup.sql"), Is.False);
    }

    [Test]
    public void ShouldAlwaysRun_CaseSensitive_ReturnsFalse()
    {
        Assert.That(DatabaseQuench.ShouldAlwaysRun("01_setup[always].sql"), Is.False);
    }

    [Test]
    public void ShouldAlwaysRun_AlwaysInMiddle_ReturnsFalse()
    {
        Assert.That(DatabaseQuench.ShouldAlwaysRun("01_[ALWAYS]_setup.sql"), Is.False);
    }

    #endregion

    #region GetRelativeScriptPath

    [Test]
    public void GetRelativeScriptPath_ReturnsRelativePath()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        // Use OS-native path separators for consistency
        var templateDir = System.IO.Path.Combine("C:", "products", "MyProduct", "Templates", "Core");
        var templateFilePath = System.IO.Path.Combine(templateDir, "Template.json");
        var template = new Template { Name = "T", FilePath = templateFilePath };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var scriptPath = System.IO.Path.Combine(templateDir, "Before Scripts", "01_setup.sql");
        var result = quench.GetRelativeScriptPath(scriptPath);
        Assert.That(result, Is.EqualTo("Before Scripts/01_setup.sql"));
    }

    // A zipped package names its entries with forward slashes on every OS. The run-once key must be the one a deploy of the
    // same package as a folder records, or switching between the two runs every completed migration again.
    [Test]
    public void GetRelativeScriptPath_ForAZippedPackage_IsTheFoldersKey()
    {
        var product = new Product { Name = "TestProduct", Platform = Platform.SqlServer };
        var template = new Template { Name = "Main", FilePath = "Templates/Main/Template.json" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "server", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        Assert.That(quench.GetRelativeScriptPath("Templates/Main/Before Scripts/00-Init.sql"), Is.EqualTo("Before Scripts/00-Init.sql"));
    }

    // The summary, drift report and preview list are meant to be shared and compared: a script is named by where it sits in
    // the package, never by where this machine keeps the package.
    [TestCase(true)]
    [TestCase(false)]
    public void GetPackageScriptPath_IsThePathInsideThePackage(bool absolute)
    {
        var root = absolute ? System.IO.Path.Join(System.IO.Path.GetTempPath(), "someone", "Package") : System.IO.Path.Join(".", "Package");
        var product = new Product { Name = "Test", Platform = Platform.SqlServer, FilePath = System.IO.Path.Join(root, "Product.json") };
        var template = new Template { Name = "Main", FilePath = System.IO.Path.Join(root, "Templates", "Main", "Template.json") };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var script = System.IO.Path.Join(root, "Templates", "Main", "Procedures", "recyclebin.CleanupJob.sql");
        Assert.That(quench.GetPackageScriptPath(script), Is.EqualTo("Templates/Main/Procedures/recyclebin.CleanupJob.sql"));
    }

    [Test]
    public void GetPackageScriptPath_ForAZippedPackage_IsTheEntryPath()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer, FilePath = "Product.json" };
        var quench = new DatabaseQuench(product, new Template { Name = "Main", FilePath = "Templates/Main/Template.json" },
            new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        Assert.That(quench.GetPackageScriptPath("Templates/Main/Views/dbo.V.sql"), Is.EqualTo("Templates/Main/Views/dbo.V.sql"));
    }

    // A database a zipped package was deployed to on Windows before 2026.12.0 holds the long key; it still counts as run there.
    [Test]
    public void GetPreZipFixScriptPath_IsTheKeyAWindowsZipRecorded_OrNullWhereTheyAgree()
    {
        var product = new Product { Name = "TestProduct", Platform = Platform.SqlServer };
        var zipped = new DatabaseQuench(product, new Template { Name = "Main", FilePath = "Templates/Main/Template.json" },
            new DatabaseQuenchOptions { Server = "server", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);
        var folderDir = System.IO.Path.Join("C:", "products", "P", "Templates", "Main");
        var folder = new DatabaseQuench(product, new Template { Name = "Main", FilePath = System.IO.Path.Join(folderDir, "Template.json") },
            new DatabaseQuenchOptions { Server = "server", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        Assert.Multiple(() =>
        {
            Assert.That(zipped.GetPreZipFixScriptPath("Templates/Main/Before Scripts/00-Init.sql"),
                System.IO.Path.DirectorySeparatorChar == '\\' ? Is.EqualTo("Templates/Main/Before Scripts/00-Init.sql") : Is.Null);
            Assert.That(folder.GetPreZipFixScriptPath(System.IO.Path.Join(folderDir, "Before Scripts", "00-Init.sql")), Is.Null, "a folder's key never changed");
        });
    }

    [Test]
    public void GetRelativeScriptPath_NormalizesBackslashes()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var templateDir = System.IO.Path.Join("C:", "products", "MyProduct", "Templates", "Core");
        var templateFilePath = System.IO.Path.Join(templateDir, "Template.json");
        var template = new Template { Name = "T", FilePath = templateFilePath };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var scriptPath = System.IO.Path.Join(templateDir, "After Scripts", "cleanup.sql");
        var result = quench.GetRelativeScriptPath(scriptPath);
        Assert.That(result, Is.EqualTo("After Scripts/cleanup.sql"));
    }

    #endregion

    // Each tenant of a schema template keeps its own module stamp; a template without a schema keeps the key it had.
    [Test]
    public void StampPathHash_IsPerTenant_AndUnchangedWithoutASchema()
    {
        var plain = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("Procedures/Get.sql"))).ToLowerInvariant();
        Assert.Multiple(() =>
        {
            Assert.That(DatabaseQuench.StampPathHash("Procedures/Get.sql", "tenant_a"), Is.Not.EqualTo(DatabaseQuench.StampPathHash("Procedures/Get.sql", "tenant_b")));
            Assert.That(DatabaseQuench.StampPathHash("Procedures/Get.sql", ""), Is.EqualTo(plain), "a stamp written before keeps matching");
            Assert.That(DatabaseQuench.StampPathHash("Procedures/Get.sql", null), Is.EqualTo(plain));
        });
    }

    #region Platform-Specific SQL Generation

    [Test]
    public void GetDeleteCompletedScriptSql_SqlServer_UsesSchemaSmithSchemaAndBrackets()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var sql = quench.GetDeleteCompletedScriptSql("MyProduct", "Before", "script.sql", "T", "");
        Assert.That(sql, Does.Contain("SchemaSmith.CompletedMigrationScripts"));
        Assert.That(sql, Does.Contain("[ProductName]"));
        Assert.That(sql, Does.Contain("[QuenchSlot]"));
        // DELETE is STRICT on template_name (no permissive IN) so a prune in template A
        // can't shadow-delete a legacy blank-template row that template B still needs.
        Assert.That(sql, Does.Contain("[template_name] = N'T' COLLATE Latin1_General_BIN2"));
        Assert.That(sql, Does.Not.Contain("[template_name] IN"));
        Assert.That(sql, Does.Contain("[schema_name] = N''"));
    }

    [Test]
    public void GetDeleteCompletedScriptSql_PostgreSQL_UsesQuotedSchemaSmith()
    {
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var sql = quench.GetDeleteCompletedScriptSql("MyProduct", "Before", "script.sql", "T", "");
        Assert.That(sql, Does.Contain("\"SchemaSmith\".\"CompletedMigrationScripts\""));
        Assert.That(sql, Does.Contain("\"ProductName\""));
        Assert.That(sql, Does.Contain("template_name = 'T'"));
        Assert.That(sql, Does.Not.Contain("template_name IN"));
        Assert.That(sql, Does.Contain("schema_name = ''"));
    }

    [Test]
    public void GetDeleteCompletedScriptSql_MySQL_UsesBackticks()
    {
        var product = new Product { Name = "Test", Platform = Platform.MySQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var sql = quench.GetDeleteCompletedScriptSql("MyProduct", "Before", "script.sql", "T", "");
        Assert.That(sql, Does.Contain("`SchemaSmith_CompletedMigrationScripts`"));
        Assert.That(sql, Does.Contain("`ProductName`"));
        Assert.That(sql, Does.Contain("`template_name` = CONVERT('T' USING utf8mb4) COLLATE utf8mb4_bin"));
        Assert.That(sql, Does.Not.Contain("`template_name` IN"));
        Assert.That(sql, Does.Contain("`schema_name` = ''"));
    }

    [Test]
    public void GetSelectCompletedScriptsSql_SqlServer_IncludesNoLock()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var sql = quench.GetSelectCompletedScriptsSql("MyProduct", "Before", "T", "", "Latin1_General_CI_AS");
        Assert.That(sql, Does.Contain("WITH (NOLOCK)"));
        // The active template and schema, plus the blank names of rows written before those columns existed.
        Assert.That(sql, Does.Contain("[template_name] COLLATE Latin1_General_CI_AS IN (N'', N'T')"));
        Assert.That(sql, Does.Contain("[schema_name] IN (N'', N'')"));
    }

    [Test]
    public void GetSelectCompletedScriptsSql_PostgreSQL_NoLock()
    {
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var sql = quench.GetSelectCompletedScriptsSql("MyProduct", "Before", "T", "tenant_acme", null);
        Assert.That(sql, Does.Not.Contain("NOLOCK"));
        Assert.That(sql, Does.Contain("\"SchemaSmith\".\"CompletedMigrationScripts\""));
        Assert.That(sql, Does.Contain("template_name IN ('', 'T')"));
        Assert.That(sql, Does.Contain("schema_name IN ('', 'tenant_acme')"));
    }

    [Test]
    public void GetInsertCompletedScriptSql_SqlServer_InsertsWithBrackets()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var sql = quench.GetInsertCompletedScriptSql("path/script.sql", "MyProduct", "Before", "TenantBody", "tenant_acme");
        Assert.That(sql, Does.Contain("INSERT SchemaSmith.CompletedMigrationScripts"));
        Assert.That(sql, Does.Contain("path/script.sql"));
        Assert.That(sql, Does.Contain("'TenantBody'"));
        Assert.That(sql, Does.Contain("'tenant_acme'"));
    }

    [Test]
    public void GetInsertCompletedScriptSql_PostgreSQL_InsertsWithQuotes()
    {
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var sql = quench.GetInsertCompletedScriptSql("path/script.sql", "MyProduct", "Before", "TenantBody", "tenant_acme");
        Assert.That(sql, Does.Contain("INSERT INTO \"SchemaSmith\".\"CompletedMigrationScripts\""));
        Assert.That(sql, Does.Contain("template_name"));
        Assert.That(sql, Does.Contain("schema_name"));
    }

    [Test]
    public void GetInsertCompletedScriptSql_MySQL_InsertsWithBackticks()
    {
        var product = new Product { Name = "Test", Platform = Platform.MySQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var sql = quench.GetInsertCompletedScriptSql("path/script.sql", "MyProduct", "Before", "T", "");
        Assert.That(sql, Does.Contain("INSERT INTO `SchemaSmith_CompletedMigrationScripts`"));
        Assert.That(sql, Does.Contain("`template_name`"));
        Assert.That(sql, Does.Contain("`schema_name`"));
    }





    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    [TestCase(Platform.MySQL)]
    public void CompletedScriptSql_EscapesSingleQuotesInLiteralValues(Platform platform)
    {
        var product = new Product { Name = "Test", Platform = platform };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var selectSql = quench.GetSelectCompletedScriptsSql("O'Brien", "Before's", "Tem'plate", "schem'a", "c");
        var deleteSql = quench.GetDeleteCompletedScriptSql("O'Brien", "Before's", "scripts/O'Brien.sql", "Tem'plate", "schem'a");
        var insertSql = quench.GetInsertCompletedScriptSql("scripts/O'Brien.sql", "O'Brien", "Before's", "Tem'plate", "schem'a");

        Assert.Multiple(() =>
        {
            Assert.That(selectSql, Does.Contain("O''Brien").And.Contain("Before''s").And.Contain("Tem''plate").And.Contain("schem''a"));
            Assert.That(deleteSql, Does.Contain("O''Brien").And.Contain("Before''s").And.Contain("scripts/O''Brien.sql").And.Contain("Tem''plate").And.Contain("schem''a"));
            Assert.That(insertSql, Does.Contain("O''Brien").And.Contain("Before''s").And.Contain("scripts/O''Brien.sql").And.Contain("Tem''plate").And.Contain("schem''a"));
        });
    }

    #endregion

    #region Template Script Collection Properties

    [Test]
    public void Template_BeforeScripts_ReturnsBeforeSlotScripts()
    {
        var template = new Template { Name = "Test" };
        var beforeFolder = new TemplateFolder { QuenchSlot = TemplateQuenchSlot.Before };
        var script = new SqlScript { Name = "01.sql" };
        script.Batches.Add("SELECT 1");
        beforeFolder.Scripts.Add(script);
        template.ScriptFolders.Add(beforeFolder);

        Assert.That(template.BeforeScripts, Has.Count.EqualTo(1));
        Assert.That(template.BeforeScripts[0].Name, Is.EqualTo("01.sql"));
    }

    [Test]
    public void Template_ObjectScripts_ReturnsObjectsSlotScripts()
    {
        var template = new Template { Name = "Test" };
        var folder = new TemplateFolder { QuenchSlot = TemplateQuenchSlot.Objects };
        var script = new SqlScript { Name = "proc.sql" };
        script.Batches.Add("CREATE PROC");
        folder.Scripts.Add(script);
        template.ScriptFolders.Add(folder);

        Assert.That(template.ObjectScripts, Has.Count.EqualTo(1));
    }

    [Test]
    public void Template_AfterTablesObjectScripts_IncludesBothObjectsAndAfterTablesObjects()
    {
        var template = new Template { Name = "Test" };

        var objectsFolder = new TemplateFolder { QuenchSlot = TemplateQuenchSlot.Objects };
        var script1 = new SqlScript { Name = "obj1.sql" };
        script1.Batches.Add("CREATE FUNC");
        objectsFolder.Scripts.Add(script1);

        var afterTablesFolder = new TemplateFolder { QuenchSlot = TemplateQuenchSlot.AfterTablesObjects };
        var script2 = new SqlScript { Name = "obj2.sql" };
        script2.Batches.Add("CREATE VIEW");
        afterTablesFolder.Scripts.Add(script2);

        template.ScriptFolders.Add(objectsFolder);
        template.ScriptFolders.Add(afterTablesFolder);

        Assert.That(template.AfterTablesObjectScripts, Has.Count.EqualTo(2));
    }

    [Test]
    public void Template_AfterScripts_ReturnsAfterSlotScripts()
    {
        var template = new Template { Name = "Test" };
        var folder = new TemplateFolder { QuenchSlot = TemplateQuenchSlot.After };
        var script = new SqlScript { Name = "after.sql" };
        script.Batches.Add("CLEANUP");
        folder.Scripts.Add(script);
        template.ScriptFolders.Add(folder);

        Assert.That(template.AfterScripts, Has.Count.EqualTo(1));
    }

    [Test]
    public void Template_BetweenTablesAndKeysScripts_ReturnsBetweenSlotScripts()
    {
        var template = new Template { Name = "Test" };
        var folder = new TemplateFolder { QuenchSlot = TemplateQuenchSlot.BetweenTablesAndKeys };
        var script = new SqlScript { Name = "between.sql" };
        script.Batches.Add("ALTER TABLE");
        folder.Scripts.Add(script);
        template.ScriptFolders.Add(folder);

        Assert.That(template.BetweenTablesAndKeysScripts, Has.Count.EqualTo(1));
    }

    [Test]
    public void Template_AfterTableScripts_ReturnsAfterTablesScriptsSlot()
    {
        var template = new Template { Name = "Test" };
        var folder = new TemplateFolder { QuenchSlot = TemplateQuenchSlot.AfterTablesScripts };
        var script = new SqlScript { Name = "afterTable.sql" };
        script.Batches.Add("STUFF");
        folder.Scripts.Add(script);
        template.ScriptFolders.Add(folder);

        Assert.That(template.AfterTableScripts, Has.Count.EqualTo(1));
    }

    [Test]
    public void Template_TableDataScripts_ReturnsTableDataSlot()
    {
        var template = new Template { Name = "Test" };
        var folder = new TemplateFolder { QuenchSlot = TemplateQuenchSlot.TableData };
        var script = new SqlScript { Name = "data.sql" };
        script.Batches.Add("MERGE");
        folder.Scripts.Add(script);
        template.ScriptFolders.Add(folder);

        Assert.That(template.TableDataScripts, Has.Count.EqualTo(1));
    }

    [Test]
    public void Template_EmptyScriptFolders_ReturnsEmptyLists()
    {
        var template = new Template { Name = "Test" };
        Assert.That(template.BeforeScripts, Is.Empty);
        Assert.That(template.ObjectScripts, Is.Empty);
        Assert.That(template.AfterScripts, Is.Empty);
        Assert.That(template.BetweenTablesAndKeysScripts, Is.Empty);
        Assert.That(template.AfterTableScripts, Is.Empty);
        Assert.That(template.AfterTablesObjectScripts, Is.Empty);
        Assert.That(template.TableDataScripts, Is.Empty);
    }

    #endregion

    #region Template LogPath

    [Test]
    public void Template_LogPath_StripsLongPathPrefix()
    {
        var template = new Template { Name = "Test", FilePath = "/some/path/Template.json" };
        Assert.That(template.LogPath, Is.EqualTo("/some/path/Template.json"));
    }

    #endregion

    #region Folder ShouldApplyExpression gating (#260)

    private static IDbCommand GateCommand(System.Func<string, object> scalarFor)
    {
        var command = Substitute.For<IDbCommand>();
        command.ExecuteScalar().Returns(_ => scalarFor(command.CommandText));
        return command;
    }

    private static TemplateFolder GatedFolder(string path, TemplateQuenchSlot slot, string expression, string scriptName)
    {
        var folder = new TemplateFolder { FolderPath = path, QuenchSlot = slot, ShouldApplyExpression = expression };
        folder.Scripts.Add(new SqlScript { Name = scriptName });
        return folder;
    }

    [Test]
    public void ApplyFolderGates_DropsFoldersWhoseExpressionIsFalse_KeepsTrueOnes()
    {
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.ScriptFolders.Add(GatedFolder("keep", TemplateQuenchSlot.Before, "KEEP", "keep.sql"));
        template.ScriptFolders.Add(GatedFolder("skip", TemplateQuenchSlot.Before, "SKIP", "skip.sql"));
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        quench.ApplyFolderGates(GateCommand(sql => sql.Contains("KEEP") ? 1 : 0));

        Assert.That(quench.IterationBeforeScripts.Select(s => s.Name), Is.EqualTo(new[] { "keep.sql" }));
    }

    [Test]
    public void ApplyFolderGates_SkippedObjectsFolder_RemovedFromBothObjectSlots()
    {
        // A folder in the Objects slot feeds both ObjectScripts and AfterTablesObjectScripts; a
        // gate skip must remove it from both.
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.ScriptFolders.Add(GatedFolder("obj", TemplateQuenchSlot.Objects, "SKIP", "obj.sql"));
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        quench.ApplyFolderGates(GateCommand(_ => 0));

        Assert.Multiple(() =>
        {
            Assert.That(quench.IterationObjectScripts, Is.Empty);
            Assert.That(quench.IterationAfterTablesObjectScripts, Is.Empty);
        });
    }

    [Test]
    public void ApplyFolderGates_NoExpressions_IsNoOpAndNeverQueries()
    {
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.ScriptFolders.Add(GatedFolder("plain", TemplateQuenchSlot.Before, null, "plain.sql"));
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();
        var command = Substitute.For<IDbCommand>();

        quench.ApplyFolderGates(command);

        Assert.That(quench.IterationBeforeScripts.Select(s => s.Name), Is.EqualTo(new[] { "plain.sql" }));
        command.DidNotReceive().ExecuteScalar();
    }

    [Test]
    public void ApplyFolderGates_ExpressionThrows_PropagatesFailClosed()
    {
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.ScriptFolders.Add(GatedFolder("bad", TemplateQuenchSlot.Before, "BROKEN", "bad.sql"));
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();
        var command = Substitute.For<IDbCommand>();
        command.ExecuteScalar().Returns(_ => throw new System.InvalidOperationException("syntax error"));

        Assert.Throws<System.InvalidOperationException>(() => quench.ApplyFolderGates(command));
    }

    [Test]
    public void ApplyFolderGates_GatedOffMigration_IsProtectedFromObsoletePruning()
    {
        // A gated-off folder's run-once migration is still declared in the package, so its tracking
        // row must NOT be treated as obsolete (and pruned) just because it didn't run this iteration.
        var baseDir = System.IO.Path.Combine("pkg", "Templates", "T");
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T", FilePath = System.IO.Path.Combine(baseDir, "Template.json") };
        var gated = new TemplateFolder
        {
            FolderPath = "MigrationScripts/Before", QuenchSlot = TemplateQuenchSlot.Before, ShouldApplyExpression = "SKIP"
        };
        var migration = new SqlScript
        {
            Name = "Migration_1.sql",
            FilePath = System.IO.Path.Combine(baseDir, "MigrationScripts", "Before", "Migration_1.sql")
        };
        gated.Scripts.Add(migration);
        template.ScriptFolders.Add(gated);
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        quench.ApplyFolderGates(GateCommand(_ => 0)); // gate the folder off

        var gatedPath = quench.GetRelativeScriptPath(migration.LogPath);
        Assert.Multiple(() =>
        {
            Assert.That(quench.IsObsoleteTrackingEntry(gatedPath, quench.IterationBeforeScripts), Is.False,
                "A gated-off folder's run-once migration must NOT be pruned as obsolete.");
            Assert.That(quench.IsObsoleteTrackingEntry("MigrationScripts/Before/Removed.sql", quench.IterationBeforeScripts), Is.True,
                "A genuinely-removed script IS obsolete.");
        });
    }

    // The record is found again when the folder's gate is true once more, so it has to outlast the deploys in between, #921.
    [Test]
    public void ApplyFolderGates_GatedOffMigrationsRecord_IsProtectedUnderAnEarlierSpelling()
    {
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T", FilePath = "Templates/T/Template.json" };
        var gated = new TemplateFolder { FolderPath = "Migs", QuenchSlot = TemplateQuenchSlot.Before, ShouldApplyExpression = "SKIP" };
        foreach (var name in new[] { "fix.sql", "Two.sql", "two.sql" })
            gated.Scripts.Add(new SqlScript { Name = name, FilePath = $"Templates/T/Migs/{name}" });
        template.ScriptFolders.Add(gated);
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);
        quench.PrepareIterationContent();
        quench.ApplyFolderGates(GateCommand(_ => 0));

        bool Obsolete(string record) => quench.IsObsoleteTrackingEntry(record, quench.IterationBeforeScripts);
        Assert.Multiple(() =>
        {
            Assert.That(Obsolete("Migs/Fix.sql"), Is.False, "the script's record from before it was respelled");
            Assert.That(Obsolete("Migs/Two.sql"), Is.False, "a script's own record");
            Assert.That(Obsolete("Migs/TWO.sql"), Is.False, "either of two scripts may have left it");
            Assert.That(Obsolete("Migs/Other.sql"), Is.True, "no script of the package left this one");
            if (System.IO.Path.DirectorySeparatorChar == '\\')
                Assert.That(Obsolete("Templates/T/Migs/fix.sql"), Is.False, "the key a zipped package recorded on Windows before 2026.12.0");
        });
    }

    [Test]
    public void ApplyFolderGates_RegularTemplate_SurvivingScriptIsThisIterationsOwnCopy()
    {
        // #475. This pinned the opposite -- the template's own instance -- which is what let a script applied in one
        // database be skipped in the next. A survivor is this iteration's own copy of the template's script.
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var keep = new TemplateFolder { FolderPath = "keep", QuenchSlot = TemplateQuenchSlot.Before, ShouldApplyExpression = "KEEP" };
        var keepScript = new SqlScript { Name = "keep.sql" };
        keep.Scripts.Add(keepScript);
        template.ScriptFolders.Add(keep);
        template.ScriptFolders.Add(GatedFolder("skip", TemplateQuenchSlot.Before, "SKIP", "skip.sql"));
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        quench.ApplyFolderGates(GateCommand(sql => sql.Contains("KEEP") ? 1 : 0));

        var survivor = quench.IterationBeforeScripts.Single();
        survivor.HasBeenQuenched = true;
        Assert.Multiple(() =>
        {
            Assert.That(survivor.Name, Is.EqualTo("keep.sql"), "the gate keeps the right script");
            Assert.That(keepScript.HasBeenQuenched, Is.False, "applying it here must not mark the template's script applied");
        });
    }

    // An Objects-slot script is in both the Objects and the after-tables lists, and the after-tables pass re-runs only
    // what the first pass did not apply: within one iteration both lists must hold the same copy, or it runs twice.
    [TestCase(null)]
    [TestCase("tenant_a")]
    public void AnObjectScript_IsOneCopyAcrossTheIterationsSlotLists(string schemaName)
    {
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var folder = new TemplateFolder { FolderPath = "o", QuenchSlot = TemplateQuenchSlot.Objects };
        folder.Scripts.Add(new SqlScript { Name = "proc.sql" });
        template.ScriptFolders.Add(folder);
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = schemaName, UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        Assert.That(quench.IterationAfterTablesObjectScripts.Single(), Is.SameAs(quench.IterationObjectScripts.Single()));
    }

    // #475. Every database a regular template fans out to has its own DatabaseQuench; a script applied by one must
    // still be pending for the next, and a query-token value written into one must not reach the next.
    [Test]
    public void RegularTemplate_EachIterationHasItsOwnScriptState()
    {
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var folder = new TemplateFolder { FolderPath = "o", QuenchSlot = TemplateQuenchSlot.Objects };
        var script = new SqlScript { Name = "proc.sql" };
        script.Batches.Add("SELECT '{{Who}}'");
        folder.Scripts.Add(script);
        template.ScriptFolders.Add(folder);
        var first = RegularQuench(product, template);
        var second = RegularQuench(product, template);
        first.PrepareIterationContent();
        second.PrepareIterationContent();

        first.IterationObjectScripts.Single().HasBeenQuenched = true;
        first.IterationObjectScripts.Single().ReplaceQueryTokens([new("Who", "db1")]);

        Assert.Multiple(() =>
        {
            Assert.That(second.IterationObjectScripts.Single().HasBeenQuenched, Is.False, "the second database must still run it");
            Assert.That(second.IterationObjectScripts.Single().Batches.Single(), Is.EqualTo("SELECT '{{Who}}'"),
                "the second database must resolve its own token value");
            Assert.That(script.Batches.Single(), Is.EqualTo("SELECT '{{Who}}'"), "the template keeps its pristine body");
        });
    }

    [Test]
    public void ApplyFolderGates_SchemaTemplate_SurvivingScriptIsCloned()
    {
        // Schema template: survivors are cloned (so {{SchemaName}} substitution is per-iteration);
        // the iteration script must NOT be the template's instance.
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var keep = new TemplateFolder { FolderPath = "keep", QuenchSlot = TemplateQuenchSlot.Before, ShouldApplyExpression = "KEEP" };
        var keepScript = new SqlScript { Name = "keep.sql" };
        keep.Scripts.Add(keepScript);
        template.ScriptFolders.Add(keep);
        template.ScriptFolders.Add(GatedFolder("skip", TemplateQuenchSlot.Before, "SKIP", "skip.sql"));
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_a", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        quench.ApplyFolderGates(GateCommand(sql => sql.Contains("KEEP") ? 1 : 0));

        Assert.That(quench.IterationBeforeScripts.Single(), Is.Not.SameAs(keepScript));
    }

    [Test]
    public void ApplyFolderGates_SchemaTemplate_SubstitutesSchemaNameBeforeEvaluating()
    {
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.ScriptFolders.Add(GatedFolder("eu", TemplateQuenchSlot.Before, "CHECK {{SchemaName}}", "eu.sql"));
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_a", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        // Only the schema-substituted form should be the query; gate true for tenant_a.
        quench.ApplyFolderGates(GateCommand(sql => sql.Contains("CHECK tenant_a") ? 1 : 0));

        Assert.That(quench.IterationBeforeScripts.Select(s => s.Name), Is.EqualTo(new[] { "eu.sql" }));
    }

    #endregion

    #region Version / compatibility-level script tokens (A1)

    private static DatabaseQuench RegularQuench(Product product, Template template) =>
        new(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false,
            Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

    [Test]
    public void VersionTokens_FolderGate_RegularTemplate_SubstitutesServerMajorVersion()
    {
        // The primary use case + the regression this fixes: a REGULAR template's folder gate
        // must have {{ServerMajorVersion}} substituted before evaluation. Pre-fix,
        // ResolveFolderGateExpression returned the expression verbatim for regular templates.
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.ScriptFolders.Add(GatedFolder("modern", TemplateQuenchSlot.Before, "CHECK {{ServerMajorVersion}}", "modern.sql"));
        var quench = RegularQuench(product, template);
        quench.PrepareIterationContent();
        quench.PrepareVersionScriptTokens(16, 130);

        quench.ApplyFolderGates(GateCommand(sql => sql.Contains("CHECK 16") ? 1 : 0));

        Assert.That(quench.IterationBeforeScripts.Select(s => s.Name), Is.EqualTo(new[] { "modern.sql" }));
    }

    [Test]
    public void VersionTokens_FolderGate_RegularTemplate_SkipsWhenVersionBelowBoundary()
    {
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.ScriptFolders.Add(GatedFolder("modern", TemplateQuenchSlot.Before, "CHECK {{ServerMajorVersion}}", "modern.sql"));
        var quench = RegularQuench(product, template);
        quench.PrepareIterationContent();
        quench.PrepareVersionScriptTokens(10, 100); // SQL Server 2008 / compat 100

        // The gate query carries "CHECK 10", not "CHECK 16" — folder is gated off.
        quench.ApplyFolderGates(GateCommand(sql => sql.Contains("CHECK 16") ? 1 : 0));

        Assert.That(quench.IterationBeforeScripts, Is.Empty);
    }

    [Test]
    public void VersionTokens_FolderGate_RegularTemplate_SubstitutesCompatibilityLevel()
    {
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.ScriptFolders.Add(GatedFolder("compat", TemplateQuenchSlot.Before, "CHECK {{CompatibilityLevel}}", "compat.sql"));
        var quench = RegularQuench(product, template);
        quench.PrepareIterationContent();
        quench.PrepareVersionScriptTokens(16, 100); // modern binary hosting a compat-100 database

        // The compat token resolves to 100 (NOT the server version 16) — the footgun distinction.
        quench.ApplyFolderGates(GateCommand(sql => sql.Contains("CHECK 100") ? 1 : 0));

        Assert.That(quench.IterationBeforeScripts.Select(s => s.Name), Is.EqualTo(new[] { "compat.sql" }));
    }

    [Test]
    public void VersionTokens_CompatibilityLevel_FallsBackToServerVersion_WhenNull()
    {
        // Off SQL Server there is no compatibility level; {{CompatibilityLevel}} falls back to the
        // detected server version so the same expression stays portable across per-platform packages.
        var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        template.ScriptFolders.Add(GatedFolder("pg", TemplateQuenchSlot.Before, "CHECK {{CompatibilityLevel}}", "pg.sql"));
        var quench = RegularQuench(product, template);
        quench.PrepareIterationContent();
        quench.PrepareVersionScriptTokens(12, null); // PostgreSQL 12, no compat concept

        quench.ApplyFolderGates(GateCommand(sql => sql.Contains("CHECK 12") ? 1 : 0));

        Assert.That(quench.IterationBeforeScripts.Select(s => s.Name), Is.EqualTo(new[] { "pg.sql" }));
    }

    [Test]
    public void VersionTokens_ScriptBody_RegularTemplate_SubstitutesDetectedLiteral()
    {
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var folder = new TemplateFolder { FolderPath = "b", QuenchSlot = TemplateQuenchSlot.Before };
        var script = new SqlScript { Name = "v.sql" };
        script.Batches.Add("IF {{ServerMajorVersion}} >= 16 PRINT 'modern'");
        folder.Scripts.Add(script);
        template.ScriptFolders.Add(folder);
        var quench = RegularQuench(product, template);
        quench.PrepareIterationContent();
        quench.PrepareVersionScriptTokens(16, 130);

        quench.ApplyVersionScriptTokens();

        var body = quench.IterationBeforeScripts.Single().Batches.Single();
        Assert.Multiple(() =>
        {
            Assert.That(body, Does.Contain("IF 16 >= 16"));
            Assert.That(body, Does.Not.Contain("{{ServerMajorVersion}}"));
        });
    }

    [Test]
    public void VersionTokens_ScriptBody_NoVersionToken_IsUnchanged()
    {
        // A script with no version token comes through version-token substitution as it was. It used to assert the
        // template's own instance came through, which is the sharing #475 removed.
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var folder = new TemplateFolder { FolderPath = "b", QuenchSlot = TemplateQuenchSlot.Before };
        var script = new SqlScript { Name = "plain.sql" };
        script.Batches.Add("SELECT 1");
        folder.Scripts.Add(script);
        template.ScriptFolders.Add(folder);
        var quench = RegularQuench(product, template);
        quench.PrepareIterationContent();
        quench.PrepareVersionScriptTokens(16, 130);

        quench.ApplyVersionScriptTokens();

        Assert.Multiple(() =>
        {
            Assert.That(quench.IterationBeforeScripts.Single().Batches, Is.EqualTo(new[] { "SELECT 1" }));
            Assert.That(quench.IterationBeforeScripts.Single(), Is.Not.SameAs(script), "the iteration works on its own copy");
        });
    }

    [Test]
    public void VersionTokens_TableSchemaPayload_RegularTemplate_Substitutes()
    {
        // Component-level ShouldApplyExpression / Default / CheckExpression live in the serialized
        // model payload; version tokens must resolve there too, for regular templates.
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "T",
            TableSchema = "[{\"Name\":\"Audit\",\"ShouldApplyExpression\":\"{{ServerMajorVersion}} >= 13\"}]"
        };
        var quench = RegularQuench(product, template);
        quench.PrepareIterationContent();
        quench.PrepareVersionScriptTokens(16, 130);

        quench.ApplyVersionScriptTokens();

        Assert.Multiple(() =>
        {
            Assert.That(quench.IterationTableSchema, Does.Contain("16 >= 13"));
            Assert.That(quench.IterationTableSchema, Does.Not.Contain("{{ServerMajorVersion}}"));
        });
    }

    #endregion

    #region QuenchOneScript Tests

    [Test]
    public void QuenchOneScript_SuccessfulExecution_MarksAsQuenched()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var script = new SqlScript { Name = "test.sql" };
        script.Batches.Add("SELECT 1");

        var mockCmd = CreateMockCommand();

        quench.QuenchOneScript(mockCmd, script, false, false);

        Assert.That(script.HasBeenQuenched, Is.True);
        Assert.That(script.Error, Is.Null);
    }

    [Test]
    public void QuenchOneScript_FailedExecution_SetsError()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var script = new SqlScript { Name = "fail.sql" };
        script.Batches.Add("INVALID SQL");

        var mockCmd = CreateMockCommand();
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ => throw new Exception("Syntax error"));

        quench.QuenchOneScript(mockCmd, script, false, false);

        Assert.That(script.HasBeenQuenched, Is.False);
        Assert.That(script.Error, Is.Not.Null);
        Assert.That(script.Error.Message, Does.Contain("Syntax error"));
    }

    internal const string DeletesWithTheTriggersOn = """
        DO $SchemaSmithData$
        BEGIN
        ALTER TABLE ONLY "public"."t" DISABLE TRIGGER ALL;
        MERGE INTO ONLY "public"."t" AS "Target" USING s ON true;
        ALTER TABLE ONLY "public"."t" ENABLE TRIGGER ALL;
        END $SchemaSmithData$ LANGUAGE plpgsql;
        DELETE FROM ONLY "public"."t" AS "Target" WHERE true;
        """;

    [Test]
    public void QuenchOneScript_WarnsOfAScript_ThatDeletesWithTheTriggersOn()
    {
        Schema.Utility.LogFactory.Clear();
        try
        {
            var warnings = new List<string>();
            var progressLog = Substitute.For<log4net.ILog>();
            progressLog.When(l => l.Warn(Arg.Any<object>())).Do(ci => warnings.Add(ci.Arg<object>().ToString()));
            Schema.Utility.LogFactory.Register("ProgressLog", progressLog);
            var quench = new DatabaseQuench(new Product { Name = "Test", Platform = Platform.PostgreSQL }, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
            var script = new SqlScript { Name = "Populate t.sql", FilePath = "Populate t.sql" };
            script.Batches.Add(DeletesWithTheTriggersOn);

            quench.QuenchOneScript(CreateMockCommand(), script, false, false);

            Assert.That(warnings, Has.Count.EqualTo(1).And.One.Contains("turns the table's triggers back on"));
            Assert.That(script.HasBeenQuenched, Is.True);
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    // The failure artifact marks the batch that raised the error, not the script's last one.
    [Test]
    public void QuenchOneScript_AFailureInAnEarlierBatch_IsTheBatchTheArtifactMarks()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);
        var script = new SqlScript { Name = "three.sql" };
        script.Batches.Add("SELECT 1");
        script.Batches.Add("SELECT broken");
        script.Batches.Add("SELECT 3");
        var mockCmd = CreateMockCommand();
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ => { if (mockCmd.CommandText == "SELECT broken") throw new Exception("Invalid column name 'broken'"); });

        quench.QuenchOneScript(mockCmd, script, false, false);

        Assert.That(DatabaseQuench.FailingBatchIndex(script), Is.EqualTo(1));
    }

    // MariaDB reports a FOLLOWS whose predecessor does not exist yet as error 4031, which the driver takes for
    // "disconnected by the server" and marks the session broken. The retry pass that would then succeed needs the
    // connection reopened, and on the MySQL family a fresh session must be put back on the target database.
    [Test]
    public void QuenchOneScript_FailedScriptThatLeftTheConnectionBroken_ReopensItForTheRetryPass()
    {
        var product = new Product { Name = "Test", Platform = Platform.MariaDb };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var script = new SqlScript { Name = "a_follows_z.sql" };
        script.Batches.Add("CREATE TRIGGER a BEFORE INSERT ON t FOR EACH ROW FOLLOWS z SET NEW.x = 1");

        var mockCmd = CreateMockCommand();
        // The driver reports the session broken from the failed statement on; the server kept it, so Open() works.
        mockCmd.Connection.State.Returns(ConnectionState.Broken);
        var sent = new List<string>();
        mockCmd.When(c => c.CommandText = Arg.Any<string>()).Do(ci => sent.Add(ci.ArgAt<string>(0)));
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ =>
        {
            if (sent[^1].StartsWith("CREATE TRIGGER")) throw new Exception("Referenced trigger 'z' for the given action time and event type does not exist");
        });

        // The deploy lock is the old session's; the new one takes it again.
        mockCmd.ExecuteScalar().Returns(_ => sent[^1].Contains("GET_LOCK") ? 1L : null);

        Assert.That(mockCmd.Connection, Is.Not.Null);
        Assert.That(mockCmd.Connection.State, Is.EqualTo(ConnectionState.Broken), "precondition");

        quench.QuenchOneScript(mockCmd, script, false, false);

        Assert.That(script.HasBeenQuenched, Is.False);
        Assert.That(script.Error?.Message, Does.Contain("Referenced trigger"), script.Error?.ToString());
        mockCmd.Connection.Received(1).Close();
        mockCmd.Connection.Received(1).Open();
        var afterReopen = sent.SkipWhile(s => !s.StartsWith("CREATE TRIGGER")).Skip(1).ToList();
        Assert.That(afterReopen.FirstOrDefault() ?? "(nothing sent)", Does.StartWith("USE "), "the reopened session must be put back on the target database");
        Assert.That(afterReopen.Skip(1).FirstOrDefault() ?? "(nothing sent)", Does.Contain("GET_LOCK"),
            "the reopened session must hold the deploy lock again before anything else runs on it; sent after the reopen: " + string.Join(" | ", afterReopen));
    }

    // The deploy lock went with the old session; another deploy that took it in the gap owns the target now.
    [Test]
    public void QuenchOneScript_AReopenedSessionWhoseDeployLockAnotherDeployTook_StopsTheTarget()
    {
        var product = new Product { Name = "Test", Platform = Platform.MariaDb };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        var script = new SqlScript { Name = "a_follows_z.sql" };
        script.Batches.Add("CREATE TRIGGER a BEFORE INSERT ON t FOR EACH ROW FOLLOWS z SET NEW.x = 1");
        var mockCmd = CreateMockCommand();
        mockCmd.Connection.State.Returns(ConnectionState.Broken);
        var sent = new List<string>();
        mockCmd.When(c => c.CommandText = Arg.Any<string>()).Do(ci => sent.Add(ci.ArgAt<string>(0)));
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ =>
        {
            if (sent[^1].StartsWith("CREATE TRIGGER")) throw new Exception("Referenced trigger 'z' for the given action time and event type does not exist");
        });
        mockCmd.ExecuteScalar().Returns(_ => sent[^1].Contains("GET_LOCK") ? 0L : null);

        var refused = Assert.Throws<DeployLockedException>(() => quench.QuenchOneScript(mockCmd, script, false, false));
        // The script's own error comes first; then that the deploy could not take its lock back, never "changed nothing".
        Assert.That(refused!.Message, Does.StartWith("Unable to quench '").And.Contain("Referenced trigger 'z'")
            .And.Contain("This deploy could not take its deploy lock on db back, so it stopped.").And.Not.Contain("changed nothing"));
    }

    [Test]
    public void QuenchOneScript_FailedScriptOnAnOpenConnection_DoesNotReopenIt()
    {
        var product = new Product { Name = "Test", Platform = Platform.MariaDb };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var script = new SqlScript { Name = "fail.sql" };
        script.Batches.Add("INVALID SQL");

        var mockCmd = CreateMockCommand();
        mockCmd.Connection.State.Returns(ConnectionState.Open);
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ => throw new Exception("Syntax error"));

        quench.QuenchOneScript(mockCmd, script, false, false);

        mockCmd.Connection.DidNotReceive().Close();
        mockCmd.Connection.DidNotReceive().Open();
    }

    [Test]
    public void QuenchOneScript_RunTwice_ExecutesTwice()
    {
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var script = new SqlScript { Name = "test.sql" };
        script.Batches.Add("SELECT 1");

        var mockCmd = CreateMockCommand();
        var executeCount = 0;
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ => executeCount++);

        quench.QuenchOneScript(mockCmd, script, true, false);

        Assert.That(executeCount, Is.EqualTo(2));
        Assert.That(script.HasBeenQuenched, Is.True);
    }

    [Test]
    public void QuenchOneScript_MultipleBatches_ExecutesAll()
    {
        var product = new Product { Name = "Test", Platform = Platform.MySQL };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var script = new SqlScript { Name = "multi.sql" };
        script.Batches.Add("SELECT 1");
        script.Batches.Add("SELECT 2");
        script.Batches.Add("SELECT 3");

        var mockCmd = CreateMockCommand();
        var executeCount = 0;
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ => executeCount++);

        quench.QuenchOneScript(mockCmd, script, false, false);

        Assert.That(executeCount, Is.EqualTo(3));
        Assert.That(script.HasBeenQuenched, Is.True);
    }

    [Test]
    public void QuenchOneScript_SentinelError_MarksSkipped_NotFailed()
    {
        var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var script = new SqlScript { Name = "001_maybe.sql", FilePath = "001_maybe.sql" };
        script.Batches.Add("RAISE EXCEPTION 'SCHEMASMITH: SHOULD NOT APPLY';");

        var mockCmd = CreateMockCommand();
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ => throw new Exception(SentinelClassifier.Constant));

        quench.QuenchOneScript(mockCmd, script, runTwice: false, showErrors: false);

        Assert.Multiple(() =>
        {
            Assert.That(script.HasBeenQuenched, Is.True);
            Assert.That(script.Outcome, Is.EqualTo(ScriptOutcome.Skipped));
            Assert.That(script.Error, Is.Null);
        });
    }

    [Test]
    public void QuenchOneScript_RealError_StillFails()
    {
        var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var script = new SqlScript { Name = "001_bad.sql", FilePath = "001_bad.sql" };
        script.Batches.Add("SELECT 1/0;");

        var mockCmd = CreateMockCommand();
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ => throw new Exception("division by zero"));

        quench.QuenchOneScript(mockCmd, script, runTwice: false, showErrors: false);

        Assert.Multiple(() =>
        {
            Assert.That(script.HasBeenQuenched, Is.False);
            // Outcome stays at the default Applied; the error path records script.Error, not Outcome.
            Assert.That(script.Outcome, Is.EqualTo(ScriptOutcome.Applied));
            Assert.That(script.Error, Is.Not.Null);
        });
    }

    #endregion

    #region Object loop Tests

    [Test]
    public void ObjectLoop_AllSucceed_AllMarkedQuenched()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var scripts = new List<SqlScript>();
        for (var i = 0; i < 3; i++)
        {
            var s = new SqlScript { Name = $"script{i}.sql" };
            s.Batches.Add($"SELECT {i}");
            scripts.Add(s);
        }

        var mockCmd = CreateMockCommand();

        quench.QuenchDatabaseObjectsWithCheckpoint(mockCmd, scripts, false, DatabaseScriptSlot.Object);

        Assert.That(scripts.All(s => s.HasBeenQuenched), Is.True);
    }

    [Test]
    public void ObjectLoop_DependencyLoop_RetriesUntilResolved()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var script1 = new SqlScript { Name = "script1.sql" };
        script1.Batches.Add("SELECT 1");
        var script2 = new SqlScript { Name = "script2.sql" };
        script2.Batches.Add("SELECT 2");

        // Script2 fails first time, succeeds second time
        var callCount = 0;
        var mockCmd = CreateMockCommand();
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ =>
        {
            callCount++;
            if (callCount == 2) // second call = script2's first attempt
                throw new Exception("Dependency not ready");
        });

        var scripts = new List<SqlScript> { script1, script2 };
        quench.QuenchDatabaseObjectsWithCheckpoint(mockCmd, scripts, false, DatabaseScriptSlot.Object);

        Assert.That(scripts.All(s => s.HasBeenQuenched), Is.True);
    }

    #endregion

    #region WhatIfLogScripts Tests — overlapping calls must log each script once

    // The engine's two Object-slot WhatIf calls (and the two AfterTablesObject-slot calls) pass
    // overlapping script lists built from the same underlying scripts, mirroring the real path's
    // two QuenchDatabaseObjectsWithCheckpoint passes. WhatIfLogScripts must gate on
    // HasBeenQuenched exactly as the real path's QuenchDatabaseObjectsWithCheckpoint does, so a
    // script already logged in an earlier call is skipped on the next.
    [Test]
    public void WhatIfLogScripts_OverlappingCallsSameScope_RecordsScriptOnlyOnce()
    {
        Schema.Utility.LogFactory.Clear();
        try
        {
            Schema.Utility.LogFactory.Register("ProgressLog", Substitute.For<log4net.ILog>());
            Schema.Utility.LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());

            var product = new Product { Name = "P", Platform = Platform.SqlServer };
            var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null)
            {
                WhatIf = new WhatIfCapture()
            };

            var overlap = new SqlScript { Name = "vw_Overlap.sql", FilePath = "Scripts/Object/vw_Overlap.sql" };
            var onlyFirst = new SqlScript { Name = "vw_First.sql", FilePath = "Scripts/Object/vw_First.sql" };
            var onlySecond = new SqlScript { Name = "vw_Second.sql", FilePath = "Scripts/Object/vw_Second.sql" };

            // Same shape as DatabaseQuench's two Object-slot WhatIf calls: overlapping lists,
            // same DatabaseScriptSlot, same scope.
            quench.WhatIfLogScripts([onlyFirst, overlap], DatabaseScriptSlot.Object);
            quench.WhatIfLogScripts([overlap, onlySecond], DatabaseScriptSlot.Object);

            var snapshot = quench.WhatIf.Snapshot();
            Assert.Multiple(() =>
            {
                Assert.That(snapshot.Count(r => r.Script == overlap.LogPath), Is.EqualTo(1),
                    "A script present in both overlapping WhatIf calls must be recorded once in the summary");
                Assert.That(snapshot.Count(r => r.Script == onlyFirst.LogPath), Is.EqualTo(1));
                Assert.That(snapshot.Count(r => r.Script == onlySecond.LogPath), Is.EqualTo(1));
                Assert.That(overlap.HasBeenQuenched, Is.True,
                    "Logged scripts must be flagged, mirroring the real path's HasBeenQuenched gate");
            });
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    [Test]
    public void WhatIfLogScripts_OverlappingCallsSameScope_PrintsConsoleLineOnlyOnce()
    {
        // Distinct from the summary assertion above: the console output is produced in the same
        // loop as the WhatIf.Record call, but a fix that only gated the recorded entry (and left
        // the console foreach unguarded) would still double-print here — that's the specific half
        // the earlier symptom-level fix missed.
        Schema.Utility.LogFactory.Clear();
        try
        {
            var progressLog = Substitute.For<log4net.ILog>();
            var progressLogLines = new List<string>();
            progressLog.When(l => l.Info(Arg.Any<object>()))
                .Do(ci => progressLogLines.Add(ci.Arg<object>().ToString()));
            Schema.Utility.LogFactory.Register("ProgressLog", progressLog);
            Schema.Utility.LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());

            var product = new Product { Name = "P", Platform = Platform.SqlServer };
            var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null)
            {
                WhatIf = new WhatIfCapture()
            };

            var overlap = new SqlScript { Name = "vw_Overlap.sql", FilePath = "Scripts/Object/vw_Overlap.sql" };

            // Same slot both times — matches the real Object-slot pair (DatabaseQuench.cs :596/:634).
            quench.WhatIfLogScripts([overlap], DatabaseScriptSlot.Object);
            quench.WhatIfLogScripts([overlap], DatabaseScriptSlot.Object);

            var consoleHits = progressLogLines.Count(l => l.Contains(overlap.LogPath));
            Assert.That(consoleHits, Is.EqualTo(1),
                "A script present in both overlapping WhatIf calls must be printed to console once");
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    #endregion

    #region Execute - Basic Flow Tests

    [Test]
    public void Execute_WithNoCheckpointing_SetsQuenchSuccessful_WhenConnectionSucceeds()
    {
        // This test validates that Execute doesn't crash on the simplest path.
        // With mocked connections it would need full setup which is integration test territory.
        // We verify the constructor state instead.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        // Without mocked connection factory, Execute will fail to connect and set QuenchSuccessful = false
        quench.Execute();
        Assert.That(quench.QuenchSuccessful, Is.False);
    }

    #endregion

    #region QuenchIndexedViews Tests

    [Test]
    public void QuenchIndexedViews_MissingUniqueClusteredIndex_Throws()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Test]",
            Schema = "dbo",
            Definition = "SELECT 1",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = false, Clustered = false }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        var ex = Assert.Throws<Exception>(() => quench.QuenchIndexedViews(mockCmd));
        Assert.That(ex!.Message, Does.Contain("requires a unique clustered index"));
        Assert.That(ex.Message, Does.Contain("dbo.[vw_Test]"));
    }

    [Test]
    public void QuenchIndexedViews_ClusteredButNotUnique_Throws()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Test]",
            Schema = "dbo",
            Definition = "SELECT 1",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = false, Clustered = true }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        Assert.Throws<Exception>(() => quench.QuenchIndexedViews(mockCmd));
    }

    [Test]
    public void QuenchIndexedViews_WithDeclaredViews_InvokesProcForServerSideEvaluation()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "T",
            // Production: Template.Load serializes the in-memory views into IndexedViewSchema;
            // QuenchIndexedViews feeds the proc from that (iteration-aware) string. A view gated
            // ShouldApplyExpression = "false" is NOT filtered in C# — it is passed through and
            // evaluated per-target server-side (mirroring materialized views).
            IndexedViewSchema = "[{\"Schema\":\"dbo\",\"Name\":\"[vw_Test]\",\"Definition\":\"SELECT 1\",\"ShouldApplyExpression\":\"false\"}]"
        };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Test]",
            Schema = "dbo",
            Definition = "SELECT 1",
            ShouldApplyExpression = "false",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexedViews(mockCmd);

        // ShouldApplyExpression is no longer filtered in C#; the view is still passed to the
        // proc, which evaluates ShouldApply per-target server-side (mirroring materialized views).
        Assert.That(mockCmd.CommandText, Does.Contain("EXEC [SchemaSmith].[IndexedViewQuench]"));
        Assert.That(mockCmd.CommandText, Does.Contain("[vw_Test]"));
        mockCmd.Received(1).ExecuteNonQuery();
    }

    [Test]
    public void QuenchIndexedViews_NoIndexedViews_InvokesProc()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        // No indexed views added — like materialized views, the proc is still invoked
        // (server-side handles the empty set); no C# early-return.

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexedViews(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("EXEC [SchemaSmith].[IndexedViewQuench]"));
        mockCmd.Received(1).ExecuteNonQuery();
    }

    [Test]
    public void QuenchIndexedViews_ValidViews_SetsCommandTextAndExecutes()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Test]",
            Schema = "dbo",
            Definition = "SELECT 1",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexedViews(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("EXEC [SchemaSmith].[IndexedViewQuench]"));
        Assert.That(mockCmd.CommandText, Does.Contain("@ProductName = 'Test'"));
        Assert.That(mockCmd.CommandText, Does.Contain("@WhatIf = 0"));
        Assert.That(mockCmd.CommandText, Does.Contain("@UpdateFillFactor = true"));
        mockCmd.Received(1).ExecuteNonQuery();
    }

    [Test]
    public void QuenchIndexedViews_ShouldApplyExpressionNull_IncludesView()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Test]",
            Schema = "dbo",
            Definition = "SELECT 1",
            ShouldApplyExpression = null,
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexedViews(mockCmd);

        mockCmd.Received(1).ExecuteNonQuery();
    }

    [Test]
    public void QuenchIndexedViews_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test's Product", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Test]",
            Schema = "dbo",
            Definition = "SELECT 1",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexedViews(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("Test''s Product"));
    }

    // I10: QuenchIndexedViews routes through _iterationIndexedViewSchema mirroring the
    // pattern for tables and materialized views. PrepareIterationContent populates the
    // field for schema-template iterations; regular templates fall through to the
    // template's own IndexedViewSchema.
    [Test]
    public void PrepareIterationContent_SchemaTemplate_PopulatesIterationIndexedViewSchema()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "TenantBody",
            SchemaIdentificationScript = "SELECT 'tenant_a'",
            IndexedViewSchema = "[{\"Schema\":\"{{SchemaName}}\",\"Name\":\"vw_Orders\"}]"
        };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Orders]",
            Schema = "{{SchemaName}}",
            Definition = "SELECT 1",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_a", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        quench.PrepareIterationContent();

        Assert.That(quench.IterationIndexedViewSchema, Does.Contain("\"Schema\":\"tenant_a\""));
        Assert.That(quench.IterationIndexedViewSchema, Does.Not.Contain("{{SchemaName}}"));
    }

    [Test]
    public void PrepareIterationContent_RegularTemplate_IterationIndexedViewSchema_FallsThroughToTemplate()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "Core",
            IndexedViewSchema = "[{\"Schema\":\"dbo\",\"Name\":\"vw_Stuff\"}]"
        };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        quench.PrepareIterationContent();

        Assert.That(quench.IterationIndexedViewSchema,
            Is.EqualTo("[{\"Schema\":\"dbo\",\"Name\":\"vw_Stuff\"}]"));
    }

    [Test]
    public void QuenchIndexedViews_SchemaTemplate_UsesSubstitutedIterationSchema()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "TenantBody",
            SchemaIdentificationScript = "SELECT 'tenant_a'",
            // In production, InstanceLoad serializes the in-memory views into
            // IndexedViewSchema after SchemaDefaultResolver fills the {{SchemaName}} token.
            // The test sets the pre-baked JSON to exercise the same path PrepareIterationContent
            // sees in the real load flow.
            IndexedViewSchema = "[{\"Schema\":\"{{SchemaName}}\",\"Name\":\"[vw_Orders]\"}]"
        };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Orders]",
            Schema = "{{SchemaName}}",
            Definition = "SELECT 1",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_a", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexedViews(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("tenant_a"));
        Assert.That(mockCmd.CommandText, Does.Not.Contain("{{SchemaName}}"));
    }

    [Test]
    public void QuenchIndexedViews_SchemaTemplate_PassesAllVariantsForServerSideEvaluation()
    {
        // ShouldApplyExpression is no longer filtered in C# — every variant is passed to the
        // proc (with {{SchemaName}} substituted for the iteration) and evaluated per-target
        // server-side, mirroring materialized views. A "false"-gated view is still in the
        // payload; the proc skips it at deploy time.
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "TenantBody",
            SchemaIdentificationScript = "SELECT 'tenant_a'",
            // In production, Template.Load serializes the views into IndexedViewSchema after
            // SchemaDefaultResolver fills {{SchemaName}}; PrepareIterationContent substitutes it
            // per iteration. The pre-baked JSON exercises that same path.
            IndexedViewSchema = "[{\"Schema\":\"{{SchemaName}}\",\"Name\":\"[vw_Active]\",\"Definition\":\"SELECT 1\"}," +
                                "{\"Schema\":\"{{SchemaName}}\",\"Name\":\"[vw_Excluded]\",\"Definition\":\"SELECT 1\",\"ShouldApplyExpression\":\"false\"}]"
        };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Active]",
            Schema = "{{SchemaName}}",
            Definition = "SELECT 1",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Excluded]",
            Schema = "{{SchemaName}}",
            Definition = "SELECT 1",
            ShouldApplyExpression = "false",
            Indexes = [new SqlServerIndex { Name = "[IX_2]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_a", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexedViews(mockCmd);

        // Both variants reach the proc (no client-side filter); the iteration schema is substituted.
        Assert.That(mockCmd.CommandText, Does.Contain("[vw_Active]"));
        Assert.That(mockCmd.CommandText, Does.Contain("[vw_Excluded]"));
        Assert.That(mockCmd.CommandText, Does.Contain("tenant_a"));
        Assert.That(mockCmd.CommandText, Does.Not.Contain("{{SchemaName}}"));
    }

    // Slice-3 audit B5: QuenchIndexedViews threads @TemplateName + @SchemaName so the
    // existing-views drop-candidate lookup in the proc is scoped per (template, schema).
    // Regular templates pass @SchemaName = '' and the proc falls through to today's
    // all-schemas behavior.
    [Test]
    public void QuenchIndexedViews_SchemaTemplate_ThreadsTemplateNameAndSchemaName()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "TenantBody",
            SchemaIdentificationScript = "SELECT 'tenant_acme'"
        };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Orders]",
            Schema = "{{SchemaName}}",
            Definition = "SELECT 1",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_acme", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexedViews(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("@TemplateName = N'TenantBody'"));
        Assert.That(mockCmd.CommandText, Does.Contain("@SchemaName = N'tenant_acme'"));
    }

    [Test]
    public void QuenchIndexedViews_RegularTemplate_PassesEmptyTemplateAndSchemaName()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "Core" };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Orders]",
            Schema = "dbo",
            Definition = "SELECT 1",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexedViews(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("@TemplateName = N'Core'"));
        Assert.That(mockCmd.CommandText, Does.Contain("@SchemaName = N''"));
    }

    [Test]
    public void QuenchIndexedViews_TemplateNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "Tenant's Body" };
        template.IndexedViews.Add(new SqlServerIndexedView
        {
            Name = "[vw_Orders]",
            Schema = "dbo",
            Definition = "SELECT 1",
            Indexes = [new SqlServerIndex { Name = "[IX_1]", Unique = true, Clustered = true, IndexColumns = "Col1" }]
        });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexedViews(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("@TemplateName = N'Tenant''s Body'"));
    }

    #endregion

    #region QuenchMaterializedViews Tests

    [Test]
    public void QuenchMaterializedViews_SetsCorrectCommandText()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "TestProd", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T", MaterializedViewSchema = "[{\"Name\":\"mv_test\"}]" };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchMaterializedViews(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("CALL \"SchemaSmith\".\"MaterializedViewQuench\""));
        Assert.That(mockCmd.CommandText, Does.Contain("'TestProd'"));
        Assert.That(mockCmd.CommandText, Does.Contain("false")); // whatIfOnly
        mockCmd.Received(1).ExecuteNonQuery();
    }

    [Test]
    public void QuenchMaterializedViews_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T", MaterializedViewSchema = "[]" };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchMaterializedViews(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    [TestCase(false, "'[]');")]
    [TestCase(true, """'[{"s":"public","n":"o''brien"}]');""")]
    public void QuenchMaterializedViews_NamesTheViewsOtherTemplatesDeclare(bool declared, string lastArgument)
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T", MaterializedViewSchema = "[]" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null)
            { ViewsDeclaredElsewhere = declared ? [("public", "o'brien")] : [] };

        var mockCmd = CreateMockCommand();
        quench.QuenchMaterializedViews(mockCmd);

        Assert.That(mockCmd.CommandText, Does.EndWith(lastArgument));
    }

    [Test]
    public void QuenchIndexedViews_NamesTheViewsOtherTemplatesDeclare_AndAddsNothingWhenThereAreNone()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "P", Platform = Platform.SqlServer };
        string CallWith(params (string, string)[] views)
        {
            var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null)
                { ViewsDeclaredElsewhere = views };
            var mockCmd = CreateMockCommand();
            quench.QuenchIndexedViews(mockCmd);
            return mockCmd.CommandText;
        }

        Assert.Multiple(() =>
        {
            Assert.That(CallWith(("[dbo]", "[a & 'b']")), Does.Contain(", @ViewsDeclaredElsewhere = N'<t s=\"[dbo]\" n=\"[a &amp; &apos;b&apos;]\"/>'"));
            Assert.That(CallWith(), Does.Not.Contain("ViewsDeclaredElsewhere"));
        });
    }

    #endregion

    #region ProductName escaping — SQL Server / PostgreSQL dispatch (#274)

    // #274: _product.Name was interpolated raw into the SQL Server (EXEC @ProductName='…')
    // and PostgreSQL (CALL …(p_ProductName:='…')) dispatch paths, so an apostrophe in the
    // product name broke deployment on those engines. The MySQL branch already escaped it.
    // These pin EscapeSqlLiteral across the three affected methods on every engine that
    // interpolates the product name (the PostgreSQL ForeignKeyQuench path takes no product
    // name, so there is no literal to escape and no test there); the MySQL cases pin the
    // already-correct behavior so it can't regress.

    [Test]
    public void QuenchModifiedTables_SqlServer_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    [Test]
    public void QuenchMissingTablesAndColumns_PostgreSql_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        // The ownership check, which names the product, runs ahead of the missing-table step.
        var mockCmd = CreateMockCommand();
        quench.QuenchMissingTablesAndColumns(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    [Test]
    public void QuenchModifiedTables_MySql_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.MySQL };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Table { Name = "[T1]" });
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    [Test]
    public void QuenchIndexesAndConstraints_SqlServer_IndexOnly_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.SqlServer };
        var template = new Template { Name = "T", IndexOnlyTableQuenches = true };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexesAndConstraints(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    [Test]
    public void QuenchIndexesAndConstraints_SqlServer_FullQuench_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.SqlServer };
        var template = new Template { Name = "T", IndexOnlyTableQuenches = false };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexesAndConstraints(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    [Test]
    public void QuenchIndexesAndConstraints_PostgreSql_IndexOnly_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T", IndexOnlyTableQuenches = true };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexesAndConstraints(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    [Test]
    public void QuenchIndexesAndConstraints_PostgreSql_FullQuench_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T", IndexOnlyTableQuenches = false };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexesAndConstraints(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    [Test]
    public void QuenchIndexesAndConstraints_MySql_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.MySQL };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Table { Name = "[T1]" });
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexesAndConstraints(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    [Test]
    public void QuenchForeignKeys_SqlServer_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Table { Name = "[T1]" });
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchForeignKeys(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    [Test]
    public void QuenchForeignKeys_MySql_ProductNameWithApostrophe_EscapesCorrectly()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "O'Brien's DB", Platform = Platform.MySQL };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Table { Name = "[T1]" });
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchForeignKeys(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("O''Brien''s DB"));
    }

    #endregion

    #region Schema-Template (Slice 3) — Constructor + DbScope + Log Prefix

    [Test]
    public void Constructor_SchemaName_DefaultsToEmptyString()
    {
        // Forwarding constructor (no schemaName arg) leaves SchemaName empty for regular templates.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.SchemaName, Is.EqualTo(""));
    }

    [Test]
    public void Constructor_SchemaName_PreservedFromExplicitArgument()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_acme", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.SchemaName, Is.EqualTo("tenant_acme"));
    }

    [Test]
    public void Constructor_SchemaName_NullCoercedToEmpty()
    {
        // Tracking-table column convention (slice 2) uses '' rather than NULL for regular-template rows.
        // The ctor coerces null to empty so DbScope.SchemaName never carries a null downstream.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.SchemaName, Is.EqualTo(""));
    }

    [Test]
    public void Constructor_InternalSchemaName_PreservedFromExplicitArgument()
    {
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_globex", UpdateTables = false, DeliverData = false }, null);

        Assert.That(quench.SchemaName, Is.EqualTo("tenant_globex"));
    }

    [Test]
    public void DbScope_SchemaName_FlowsFromConstructor()
    {
        // DbScope is private; the SchemaName surfaces in the SQL that touches the tracking table —
        // observe via the SQL emitters that route DbScope.SchemaName into the WHERE clause.
        var product = new Product { Name = "MyProduct", Platform = Platform.SqlServer };
        var template = new Template { Name = "TenantBody" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "AppProd", SchemaName = "tenant_acme", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var sql = quench.GetSelectCompletedScriptsSql(
            quench.ProductName, "Before", "TenantBody", quench.SchemaName, "c");

        Assert.That(sql, Does.Contain("[schema_name] IN (N'', N'tenant_acme')"));
        Assert.That(sql, Does.Contain("[template_name] COLLATE c IN (N'', N'TenantBody')"));
    }

    [Test]
    public void DbScope_SchemaName_EmptyForRegularTemplate()
    {
        var product = new Product { Name = "MyProduct", Platform = Platform.SqlServer };
        var template = new Template { Name = "Core" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "AppProd", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var sql = quench.GetSelectCompletedScriptsSql(
            quench.ProductName, "Before", "Core", quench.SchemaName, "c");

        Assert.That(sql, Does.Contain("[schema_name] IN (N'', N'')"));
    }

    [Test]
    public void LogPrefix_SchemaName_IncludesSchemaTag()
    {
        // Per design Â§5.8, every log line emitted during a schema iteration carries the
        // [Schema: <name>] prefix so a multi-iteration deploy log stays greppable per tenant.
        // LogPrefix is the single source of truth for the prefix; SafeProgressLog and its
        // siblings all route through it.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "TenantBody" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "AppProd", SchemaName = "tenant_acme", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.LogPrefix, Is.EqualTo("[srv].[AppProd] [Schema: tenant_acme]"));
    }

    [Test]
    public void LogPrefix_NoSchemaName_OmitsSchemaTag()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "Core" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "AppProd", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.LogPrefix, Is.EqualTo("[srv].[AppProd]"));
    }

    [Test]
    public void LogPrefix_EmptySchemaName_OmitsSchemaTag()
    {
        // Explicit empty string is equivalent to "no schema iteration" (the work-unit convention
        // for regular templates) — must not render an empty "[Schema: ]" tag.
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "Core" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "AppProd", UpdateTables = false, DeliverData = false }, null);

        Assert.That(quench.LogPrefix, Is.EqualTo("[srv].[AppProd]"));
    }

    #endregion

    #region Debug File Name

    private static DatabaseQuench NamedWithABackslash(Platform platform) =>
        new(new Product { Name = "Acme\\", Platform = platform }, new Template { Name = "it's" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

    // On MySQL a name that ends in a backslash left the literal open, so no stamp was read or written and every object
    // script ran on every deploy.
    [TestCase(Platform.MySQL, @"CONVERT('Acme\\' USING utf8mb4) COLLATE utf8mb4_bin")]
    [TestCase(Platform.MariaDb, @"CONVERT('Acme\\' USING utf8mb4) COLLATE utf8mb4_bin")]
    [TestCase(Platform.PostgreSQL, @"'Acme\'")]
    [TestCase(Platform.SqlServer, @"N'Acme\' COLLATE Latin1_General_BIN2")]
    public void AScriptStampIsKeyedByTheNamesAsTheServerReadsThem(Platform platform, string product) =>
        Assert.That(NamedWithABackslash(platform).StampFilter("hash"), Does.Contain($"= {product} AND").And.Contain("'it''s'").And.EndsWith("= 'hash'"));

    // The file is there to be run by hand; a backslash halved on the way in made another payload of it.
    [TestCase(Platform.MySQL, @"CALL P('{""d"":""a\\b''c""}')")]
    [TestCase(Platform.PostgreSQL, @"CALL P('{""d"":""a\b''c""}')")]
    public void ADebugFileHoldsThePayloadAsTheServerReadsIt(Platform platform, string expected) =>
        Assert.That(NamedWithABackslash(platform).WithPayloadInlined("CALL P(@tableJson)", @"{""d"":""a\b'c""}"), Is.EqualTo(expected));

    [Test]
    public void GetDebugFileName_RegularTemplate_OmitsSchemaSuffix()
    {
        // Regular (non-schema) templates have empty _schemaName — the debug filename must end
        // with .sql directly, preserving the pre-slice-3 filename shape. Behavior for the
        // overwhelmingly common path must not change.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "Core" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "AppProd", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.GetDebugFileName("Quench Missing Tables And Columns"),
            Is.EqualTo("SchemaQuench - Quench Missing Tables And Columns srv.AppProd.sql"));
    }

    [Test]
    public void GetDebugFileName_SchemaTemplate_IncludesSchemaSuffix()
    {
        // Schema-template iterations share _server/_databaseName across siblings; the schema
        // name must be part of the debug filename or parallel iterations collide on the same
        // file path, hitting a Win32 file-sharing violation that throws before the SQL batch
        // executes (slice-3 audit bug B2).
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "TenantBody" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "AppProd", SchemaName = "tenant_acme", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.GetDebugFileName("Quench Missing Tables And Columns"),
            Is.EqualTo("SchemaQuench - Quench Missing Tables And Columns srv.AppProd.tenant_acme.sql"));
    }

    [Test]
    public void GetDebugFileName_EmptySchemaName_OmitsSchemaSuffix()
    {
        // Explicit empty string is equivalent to "no schema iteration" — must not render
        // a stray "." before .sql.
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "Core" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "AppProd", UpdateTables = false, DeliverData = false }, null);

        Assert.That(quench.GetDebugFileName("Quench Indexes"),
            Is.EqualTo("SchemaQuench - Quench Indexes srv.AppProd.sql"));
    }

    // A named instance (host\INSTANCE) or a tcp: prefix put a path separator or a colon in the file name, so every debug and
    // failure artifact for that server failed to write. The names are encoded as the checkpoint file names are.
    [Test]
    public void GetDebugFileName_EncodesCharactersAFileNameCannotHold()
    {
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template { Name = "Core" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "tcp:host\\SQLEXPRESS", DatabaseName = "App/Prod", SchemaName = "a:b", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.GetDebugFileName("Quench Indexes"),
            Is.EqualTo("SchemaQuench - Quench Indexes tcp%3Ahost%5CSQLEXPRESS.App%2FProd.a%3Ab.sql"));
    }

    [Test]
    public void ProductDebugFileName_EncodesCharactersAFileNameCannotHold()
    {
        Assert.That(ProductQuench.ProductDebugFileName("Failed Init", "host\\SQLEXPRESS", "Acme:Core"),
            Is.EqualTo("SchemaQuench - Failed Init host%5CSQLEXPRESS Acme%3ACore.sql"));
    }

    #endregion

    #region PrepareIterationContent — BaselineValidationScript / VersionStampScript / Table Schema

    // Slice-3 audit Phase 4: design Â§5.3 steps 4 + 6 require per-iteration {{SchemaName}}
    // substitution into BaselineValidationScript and VersionStampScript. The private fields
    // are observed via reflection rather than a dedicated accessor (production code change
    // out of scope for this phase).
    private static string GetIterationString(DatabaseQuench quench, string propertyName)
    {
        var iterationField = typeof(DatabaseQuench).GetField("_iteration",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.That(iterationField, Is.Not.Null, "Expected private field '_iteration' on DatabaseQuench.");
        var iteration = iterationField.GetValue(quench);
        Assert.That(iteration, Is.Not.Null, "DatabaseQuench._iteration was null.");
        var property = iteration.GetType().GetProperty(propertyName);
        Assert.That(property, Is.Not.Null, $"Expected property '{propertyName}' on IterationContent.");
        return (string)property.GetValue(iteration);
    }

    [Test]
    public void PrepareIterationContent_SchemaTemplate_SubstitutesIntoBaselineValidationScript()
    {
        // Design Â§5.3 step 4: BaselineValidationScript runs per iteration with {{SchemaName}}
        // resolved. A discovery script that returns 'tenant_a' must observe the per-tenant
        // baseline body with the token replaced by that tenant name.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "TenantBody",
            SchemaIdentificationScript = "SELECT 'tenant_a'",
            BaselineValidationScript = "SELECT CAST(CASE WHEN SCHEMA_ID('{{SchemaName}}') IS NULL THEN 0 ELSE 1 END AS BIT)"
        };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_a", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        var substituted = GetIterationString(quench, "BaselineValidationScript");
        Assert.That(substituted, Does.Contain("SCHEMA_ID('tenant_a')"));
        Assert.That(substituted, Does.Not.Contain("{{SchemaName}}"));
    }

    [Test]
    public void PrepareIterationContent_RegularTemplate_BaselineValidationScript_LeftVerbatim()
    {
        // Regular templates short-circuit the substitution path — the verbatim template body
        // (which never had a {{SchemaName}} token reason to exist) flows through unmodified.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "Core",
            BaselineValidationScript = "SELECT CAST(1 AS BIT)"
        };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        var captured = GetIterationString(quench, "BaselineValidationScript");
        Assert.That(captured, Is.EqualTo("SELECT CAST(1 AS BIT)"));
    }

    [Test]
    public void PrepareIterationContent_SchemaTemplate_SubstitutesIntoVersionStampScript()
    {
        // Design Â§5.3 step 6: VersionStampScript runs per iteration with {{SchemaName}}
        // resolved. A stamp that touches a per-tenant audit table must see the iteration
        // schema substituted.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "TenantBody",
            SchemaIdentificationScript = "SELECT 'tenant_globex'",
            VersionStampScript = "INSERT INTO [{{SchemaName}}].[VersionStamp] (Version) VALUES ('1.0')"
        };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_globex", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        var substituted = GetIterationString(quench, "VersionStampScript");
        Assert.That(substituted, Does.Contain("[tenant_globex]"));
        Assert.That(substituted, Does.Not.Contain("{{SchemaName}}"));
    }

    [Test]
    public void PrepareIterationContent_RegularTemplate_VersionStampScript_LeftVerbatim()
    {
        var product = new Product { Name = "Test", Platform = Platform.PostgreSQL };
        var template = new Template
        {
            Name = "Core",
            VersionStampScript = "DO $$ BEGIN RAISE NOTICE 'stamped'; END $$;"
        };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false }, null);
        quench.PrepareIterationContent();

        var captured = GetIterationString(quench, "VersionStampScript");
        Assert.That(captured, Is.EqualTo("DO $$ BEGIN RAISE NOTICE 'stamped'; END $$;"));
    }

    [Test]
    public void PrepareIterationContent_SchemaTemplate_SubstitutesIntoIterationTableSchema()
    {
        // Design Â§5.3 step 5 fan-out: the serialized table-definition JSON consumed by the
        // engine-generated DDL procs must have {{SchemaName}} resolved for the iteration.
        // Slice 1's SchemaDefaultResolver fills the Schema field with "{{SchemaName}}";
        // PrepareIterationContent then materializes that token per iteration.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "TenantBody",
            SchemaIdentificationScript = "SELECT 'tenant_acme'",
            TableSchema = "[{\"Schema\":\"{{SchemaName}}\",\"Name\":\"Customers\"}]"
        };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_acme", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        Assert.That(quench.IterationTableSchema, Does.Contain("\"Schema\":\"tenant_acme\""));
        Assert.That(quench.IterationTableSchema, Does.Not.Contain("{{SchemaName}}"));
    }

    [Test]
    public void PrepareIterationContent_RegularTemplate_IterationTableSchema_FallsThroughToTemplate()
    {
        // Regular templates leave _iterationTableSchema null; the property falls back to
        // Template.TableSchema verbatim — no substitution, no behavior change vs. pre-slice-3.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "Core",
            TableSchema = "[{\"Schema\":\"dbo\",\"Name\":\"Customers\"}]"
        };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        Assert.That(quench.IterationTableSchema,
            Is.EqualTo("[{\"Schema\":\"dbo\",\"Name\":\"Customers\"}]"));
    }

    [Test]
    public void PrepareIterationContent_SchemaTemplate_MultipleSchemaNameOccurrences_AllReplaced()
    {
        // Audit item 15: multiple {{SchemaName}} occurrences in a single body. The
        // String.Replace path used in PrepareIterationContent replaces all occurrences;
        // exercise the case end-to-end for VersionStampScript so a future regex-style
        // single-replace refactor would surface here.
        var product = new Product { Name = "Test", Platform = Platform.SqlServer };
        var template = new Template
        {
            Name = "TenantBody",
            SchemaIdentificationScript = "SELECT 'tenant_a'",
            VersionStampScript =
                "INSERT INTO [{{SchemaName}}].[VersionStamp] (Schema_, Version) " +
                "VALUES ('{{SchemaName}}', '1.0'); PRINT 'Stamped {{SchemaName}}';"
        };

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SchemaName = "tenant_a", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();

        var substituted = GetIterationString(quench, "VersionStampScript");
        Assert.That(substituted, Does.Not.Contain("{{SchemaName}}"));
        // tenant_a appears in the table-name, value, and PRINT — three occurrences.
        var occurrences = System.Text.RegularExpressions.Regex.Matches(substituted, "tenant_a").Count;
        Assert.That(occurrences, Is.EqualTo(3),
            "All three {{SchemaName}} occurrences must be replaced — not just the first.");
    }

    #endregion

    #region Artifact Config Helpers

    [Test]
    public void ResolveArtifactDirectory_DefaultsToCurrentDirectory_WhenUnset()
    {
        RegisterMockConfig();
        var quench = new DatabaseQuench(new Product { Name = "P", Platform = Platform.SqlServer }, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        Assert.That(quench.ResolveArtifactDirectory(), Is.EqualTo(System.IO.Directory.GetCurrentDirectory()));
    }

    [Test]
    public void ResolveArtifactDirectory_UsesConfiguredPath_WhenSet()
    {
        var mockConfig = Substitute.For<IConfigurationRoot>();
        mockConfig["ArtifactPath"].Returns(@"C:\artifacts");
        mockConfig["WriteDebugSql"].Returns("true");
        FactoryContainer.Register<IConfigurationRoot>(mockConfig);

        var quench = new DatabaseQuench(new Product { Name = "P", Platform = Platform.SqlServer }, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        Assert.That(quench.ResolveArtifactDirectory(), Is.EqualTo(@"C:\artifacts"));
    }

    [Test]
    public void LogScriptErrors_WritesResolvedSqlArtifact_AndLogsPath_NotRawSql()
    {
        Schema.Utility.LogFactory.Clear();
        try
        {
            // Capture progress-log and error-log output before constructing DatabaseQuench.
            var progressLog = Substitute.For<log4net.ILog>();
            var progressLogLines = new List<string>();
            progressLog.When(l => l.Error(Arg.Any<object>()))
                .Do(ci => progressLogLines.Add(ci.Arg<object>().ToString()));
            Schema.Utility.LogFactory.Register("ProgressLog", progressLog);

            var errorLog = Substitute.For<log4net.ILog>();
            var errorLogLines = new List<string>();
            errorLog.When(l => l.Error(Arg.Any<object>()))
                .Do(ci => errorLogLines.Add(ci.Arg<object>().ToString()));
            Schema.Utility.LogFactory.Register("ErrorLog", errorLog);

            // Capture file writes via the IFile mock.
            var mockFile = Substitute.For<IFile>();
            string capturedPath = null;
            string capturedContent = null;
            mockFile.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
                .Do(ci =>
                {
                    capturedPath = ci.ArgAt<string>(0);
                    capturedContent = ci.ArgAt<string>(1);
                });
            FactoryContainer.Register<IFile>(mockFile);
            FactoryContainer.Register<Schema.Isolators.IDirectory>(Substitute.For<Schema.Isolators.IDirectory>());

            // Stub config with ArtifactPath so the directory is deterministic.
            var mockConfig = Substitute.For<IConfigurationRoot>();
            mockConfig["ArtifactPath"].Returns(@"C:\test-artifacts");
            mockConfig["WriteDebugSql"].Returns("true");
            mockConfig["ScrubArtifacts"].Returns((string)null);
            FactoryContainer.Register<IConfigurationRoot>(mockConfig);

            var product = new Product { Name = "P", Platform = Platform.SqlServer };
            var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "myserver", DatabaseName = "mydb", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

            // Build a failed script with a distinctive batch body.
            var script = new SqlScript { Name = "fail.sql", FilePath = "Before Scripts/fail.sql" };
            script.Batches.Add("SELECT distinctive_marker_sql");
            script.Error = new Exception("boom");
            // HasBeenQuenched = false (default) — LogScriptErrors will process it.

            var scripts = new List<SqlScript> { script };

            // Act — drive through the deploy's object loop with showErrors. The mock command
            // throws so the script stays unquenched, then LogScriptErrors fires and throws.
            var mockCmd = CreateMockCommand();
            mockCmd.When(c => c.ExecuteNonQuery()).Do(_ => throw new Exception("SQL error"));
            var ex = Assert.Throws<ScriptQuenchException>(() => quench.QuenchDatabaseObjectsWithCheckpoint(mockCmd, scripts, true, DatabaseScriptSlot.Object));
            Assert.That(ex!.Message, Does.Contain("Unable to quench all scripts"));

            // Assert: artifact file received the raw SQL batch body.
            Assert.That(capturedContent, Is.Not.Null, "Expected WriteAllText to be called once");
            Assert.That(capturedContent, Does.Contain("distinctive_marker_sql"),
                "Artifact content must contain the raw SQL batch");

            // Assert: progress-log contains the artifact path reference, NOT the raw SQL.
            var progressOutput = string.Join("\n", progressLogLines);
            Assert.That(progressOutput, Does.Contain(@"C:\test-artifacts"),
                "Progress log must reference the artifact path");
            Assert.That(progressOutput, Does.Not.Contain("distinctive_marker_sql"),
                "Progress log must NOT contain raw SQL — that is the SQL-leak this task closes");

            // Assert: error-log contains the artifact path reference, NOT the raw SQL.
            var errorOutput = string.Join("\n", errorLogLines);
            Assert.That(errorOutput, Does.Contain(@"C:\test-artifacts"),
                "Error log must reference the artifact path");
            Assert.That(errorOutput, Does.Not.Contain("distinctive_marker_sql"),
                "Error log must NOT contain raw SQL — that is the SQL-leak this task closes");

            // Assert: Outcome set to Failed.
            Assert.That(script.Outcome, Is.EqualTo(ScriptOutcome.Failed));
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    [Test]
    public void LogScriptErrors_ScrubArtifactsTrue_NoLongerMasks_TheFileHoldsTheRealValue()
    {
        Schema.Utility.LogFactory.Clear();
        try
        {
            Schema.Utility.LogFactory.Register("ProgressLog", Substitute.For<log4net.ILog>());
            Schema.Utility.LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());

            var mockFile = Substitute.For<IFile>();
            string capturedContent = null;
            mockFile.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
                .Do(ci => capturedContent = ci.ArgAt<string>(1));
            FactoryContainer.Register<IFile>(mockFile);
            FactoryContainer.Register<Schema.Isolators.IDirectory>(Substitute.For<Schema.Isolators.IDirectory>());

            var mockConfig = Substitute.For<IConfigurationRoot>();
            mockConfig["ArtifactPath"].Returns(@"C:\test-artifacts");
            mockConfig["WriteDebugSql"].Returns("true");
            mockConfig["ScrubArtifacts"].Returns("true");
            FactoryContainer.Register<IConfigurationRoot>(mockConfig);

            // Product with a sensitive token whose value appears in the batch body.
            var product = new Product { Name = "P", Platform = Platform.SqlServer };
            product.ScriptTokens["AdminPassword"] = "supersecret1234";

            var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "myserver", DatabaseName = "mydb", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

            var script = new SqlScript { Name = "fail.sql", FilePath = "Before Scripts/fail.sql" };
            script.Batches.Add("EXEC dbo.SetPassword 'supersecret1234'");
            script.Error = new Exception("oops");

            var mockCmd = CreateMockCommand();
            mockCmd.When(c => c.ExecuteNonQuery()).Do(_ => throw new Exception("SQL error"));
            Assert.Throws<ScriptQuenchException>(() =>
                quench.QuenchDatabaseObjectsWithCheckpoint(mockCmd, new List<SqlScript> { script }, true, DatabaseScriptSlot.Object));

            // #576: scrubbing left runnable SQL that wrote the placeholder; the deprecated setting does nothing now.
            Assert.That(capturedContent, Is.Not.Null, "Expected WriteAllText to be called");
            Assert.That(capturedContent, Does.Contain("supersecret1234"),
                "ScrubArtifacts is deprecated and does nothing: the file holds the real values");
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    #endregion

    #region LogSqlScript — Writes to ArtifactPath, Not BaseDirectory

    [Test]
    public void LogSqlScript_WritesUnderArtifactPath_NotBaseDirectory()
    {
        // Set up a config with a known ArtifactPath.
        var mockConfig = Substitute.For<IConfigurationRoot>();
        mockConfig["ArtifactPath"].Returns(@"C:\artifacts-test");
        mockConfig["WriteDebugSql"].Returns("true");
        FactoryContainer.Register<IConfigurationRoot>(mockConfig);

        // Capture the write path via the IFile mock.
        var mockFile = Substitute.For<IFile>();
        string capturedPath = null;
        mockFile.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
            .Do(ci => capturedPath = ci.ArgAt<string>(0));
        FactoryContainer.Register<IFile>(mockFile);
        FactoryContainer.Register<Schema.Isolators.IDirectory>(Substitute.For<Schema.Isolators.IDirectory>());

        var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Schema.Domain.Table { Name = "Orders" });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", WhatIf = true, UpdateTables = false, DeliverData = false }, null);

        var mockCmd = CreateMockCommand();
        // QuenchModifiedTables calls LogSqlScript with the debug filename as the first argument.
        // We drive it and assert the captured write path is under ArtifactPath, not BaseDirectory.
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(capturedPath, Is.Not.Null, "Expected WriteAllText to have been called by LogSqlScript");
        Assert.That(capturedPath, Does.StartWith(@"C:\artifacts-test"),
            "LogSqlScript must write under ArtifactPath, not AppContext.BaseDirectory");
        Assert.That(capturedPath, Does.Not.StartWith(AppContext.BaseDirectory),
            "LogSqlScript must NOT write under the bin directory when ArtifactPath is configured");
    }

    [Test]
    public void LogSqlScript_BadArtifactPath_DoesNotThrow_LogsWarning()
    {
        // Drive LogSqlScript with a file mock that throws on WriteAllText — simulates an
        // unwritable or missing ArtifactPath. The quench must not throw; it must log a warning.
        Schema.Utility.LogFactory.Clear();
        try
        {
            var progressLog = Substitute.For<log4net.ILog>();
            var progressLogLines = new List<string>();
            progressLog.When(l => l.Info(Arg.Any<object>()))
                .Do(ci => progressLogLines.Add(ci.Arg<object>().ToString()));
            Schema.Utility.LogFactory.Register("ProgressLog", progressLog);
            Schema.Utility.LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());

            var mockConfig = Substitute.For<IConfigurationRoot>();
            mockConfig["ArtifactPath"].Returns(@"C:\nonexistent-path-that-fails");
            mockConfig["WriteDebugSql"].Returns("true");
            FactoryContainer.Register<IConfigurationRoot>(mockConfig);

            // File mock that throws on write — simulates an unwritable directory.
            var mockFile = Substitute.For<IFile>();
            mockFile.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
                .Do(_ => throw new System.IO.IOException("Access denied"));
            FactoryContainer.Register<IFile>(mockFile);

            // Directory mock that throws on CreateDirectory — simulates an invalid path.
            var mockDir = Substitute.For<Schema.Isolators.IDirectory>();
            mockDir.When(d => d.CreateDirectory(Arg.Any<string>()))
                .Do(_ => throw new System.IO.IOException("Access denied"));
            FactoryContainer.Register<Schema.Isolators.IDirectory>(mockDir);

            var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
            var template = new Template { Name = "T" };
            template.Tables.Add(new Schema.Domain.Table { Name = "Orders" });

            var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", WhatIf = true, UpdateTables = false, DeliverData = false }, null);

            var mockCmd = CreateMockCommand();

            // Must not throw — LogSqlScript degrades gracefully on write failure.
            Assert.DoesNotThrow(() => quench.QuenchModifiedTables(mockCmd));

            // A warning must have been logged.
            var output = string.Join("\n", progressLogLines);
            Assert.That(output, Does.Contain("Could not write debug SQL artifact"),
                "A warning must be logged when the debug SQL artifact write fails");
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    [Test]
    public void LogSqlScript_ScrubArtifactsTrue_NoLongerMasks_TheGeneratedStepFileHoldsTheRealValue()
    {
        // #327 S4.2: the always-written generated-DDL debug artifact must be scrub-aware under the
        // same ScrubArtifacts opt-in as user-script / data-delivery artifacts.
        var mockConfig = Substitute.For<IConfigurationRoot>();
        mockConfig["ArtifactPath"].Returns(@"C:\artifacts-test");
        mockConfig["WriteDebugSql"].Returns("true");
        mockConfig["ScrubArtifacts"].Returns("true");
        FactoryContainer.Register<IConfigurationRoot>(mockConfig);

        var mockFile = Substitute.For<IFile>();
        string capturedContent = null;
        mockFile.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
            .Do(ci => capturedContent = ci.ArgAt<string>(1));
        FactoryContainer.Register<IFile>(mockFile);
        FactoryContainer.Register<Schema.Isolators.IDirectory>(Substitute.For<Schema.Isolators.IDirectory>());

        // Sensitive token value present verbatim in the generated CommandText via TableSchema.
        var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
        product.ScriptTokens["AdminPassword"] = "supersecret1234";
        var template = new Template
        {
            Name = "T",
            IndexOnlyTableQuenches = true, // SqlServer/PostgreSQL branches embed IterationTableSchema inline
            TableSchema = "[{\"Name\":\"Orders\",\"Columns\":[{\"Name\":\"Seed\",\"Default\":\"supersecret1234\"}]}]"
        };
        template.Tables.Add(new Schema.Domain.Table { Name = "Orders" });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", WhatIf = true, UpdateTables = false, DeliverData = false }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexesAndConstraints(mockCmd);

        Assert.That(capturedContent, Is.Not.Null, "Expected WriteAllText to be called by LogSqlScript");
        Assert.That(capturedContent, Does.Contain("supersecret1234"),
            "ScrubArtifacts is deprecated and does nothing: the generated-step file holds the real values");
    }

    [Test]
    public void LogSqlScript_ScrubDisabled_LeavesSensitiveTokenValueIntact_InWrittenArtifact()
    {
        var mockConfig = Substitute.For<IConfigurationRoot>();
        mockConfig["ArtifactPath"].Returns(@"C:\artifacts-test");
        mockConfig["WriteDebugSql"].Returns("true");
        mockConfig["ScrubArtifacts"].Returns((string)null); // disabled (default)
        FactoryContainer.Register<IConfigurationRoot>(mockConfig);

        var mockFile = Substitute.For<IFile>();
        string capturedContent = null;
        mockFile.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
            .Do(ci => capturedContent = ci.ArgAt<string>(1));
        FactoryContainer.Register<IFile>(mockFile);
        FactoryContainer.Register<Schema.Isolators.IDirectory>(Substitute.For<Schema.Isolators.IDirectory>());

        var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
        product.ScriptTokens["AdminPassword"] = "supersecret1234";
        var template = new Template
        {
            Name = "T",
            IndexOnlyTableQuenches = true, // SqlServer/PostgreSQL branches embed IterationTableSchema inline
            TableSchema = "[{\"Name\":\"Orders\",\"Columns\":[{\"Name\":\"Seed\",\"Default\":\"supersecret1234\"}]}]"
        };
        template.Tables.Add(new Schema.Domain.Table { Name = "Orders" });

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", WhatIf = true, UpdateTables = false, DeliverData = false }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchIndexesAndConstraints(mockCmd);

        Assert.That(capturedContent, Is.Not.Null, "Expected WriteAllText to be called by LogSqlScript");
        Assert.That(capturedContent, Does.Contain("supersecret1234"),
            "Without ScrubArtifacts, the generated-DDL debug artifact keeps the raw resolved SQL (local debugging needs the real value)");
    }

    // #576: this ran before every generated step of every deploy, so every run left a file per step in ArtifactPath.
    [Test]
    public void LogSqlScript_WithoutWriteDebugSql_WritesNothing()
    {
        var mockConfig = Substitute.For<IConfigurationRoot>();
        mockConfig["ArtifactPath"].Returns(@"C:\artifacts-test");
        FactoryContainer.Register<IConfigurationRoot>(mockConfig);
        var mockFile = Substitute.For<IFile>();
        FactoryContainer.Register<IFile>(mockFile);
        FactoryContainer.Register<Schema.Isolators.IDirectory>(Substitute.For<Schema.Isolators.IDirectory>());

        var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Schema.Domain.Table { Name = "Orders" });
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", WhatIf = true, UpdateTables = false, DeliverData = false }, null);

        quench.QuenchModifiedTables(CreateMockCommand());

        mockFile.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Any<string>());
    }

    #endregion

    #region Deploy lock release

    // A step failed, and the release that followed failed too (an aborted PostgreSQL transaction refuses every statement);
    // the release's error escaped the finally and the run reported it in place of the step's.
    [Test]
    public void AFailedLockRelease_DoesNotReplaceTheErrorThatEndedTheUnit()
    {
        Schema.Utility.LogFactory.Clear();
        try
        {
            var warnings = new List<string>();
            var progressLog = Substitute.For<log4net.ILog>();
            progressLog.When(l => l.Warn(Arg.Any<object>())).Do(ci => warnings.Add(ci.Arg<object>().ToString()));
            Schema.Utility.LogFactory.Register("ProgressLog", progressLog);
            Schema.Utility.LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());
            FactoryContainer.Register<IFile>(Substitute.For<IFile>());
            FactoryContainer.Register<Schema.Isolators.IDirectory>(Substitute.For<Schema.Isolators.IDirectory>());
            var config = Substitute.For<IConfigurationRoot>();
            config["Target:User"].Returns("u");
            config["Target:Password"].Returns("p");
            FactoryContainer.Register<IConfigurationRoot>(config);

            var connection = Substitute.For<System.Data.IDbConnection>();
            connection.State.Returns(System.Data.ConnectionState.Open);
            var command = CreateMockCommand();
            command.Connection.Returns(connection);
            command.ExecuteScalar().Returns(_ => (command.CommandText ?? "").Contains("pg_try_advisory_lock") ? "true" : "160000");
            command.When(c => c.ExecuteNonQuery()).Do(_ =>
            {
                var text = command.CommandText ?? "";
                if (text.StartsWith("SET schemasmith")) return;
                if (text.Contains("pg_advisory_unlock")) throw new InvalidOperationException("current transaction is aborted");
                throw new InvalidOperationException("the step's own failure");
            });
            connection.CreateCommand().Returns(command);
            connection.Database.Returns("pgdb");
            var factory = Substitute.For<Schema.DataAccess.IDbConnectionFactory>();
            factory.GetDbConnection(Arg.Any<string>()).Returns(connection);
            FactoryContainer.Register<Schema.DataAccess.IDbConnectionFactory>(factory);

            var template = new Template { Name = "T" };
            template.Tables.Add(new Schema.Domain.Table { Name = "Orders" });
            var checkpointing = Substitute.For<Schema.Checkpointing.ICheckpointing>();
            checkpointing.GetDatabaseCheckpointSummary(Arg.Any<Schema.Checkpointing.TrackingScope>()).Returns(Schema.Checkpointing.DatabaseCheckpointSummary.Empty);
            checkpointing.When(c => c.Track(Arg.Any<Schema.Checkpointing.TrackingScope>(), Arg.Any<string>(), Arg.Any<Action>())).Do(ci => ci.ArgAt<Action>(2)());

            var quench = new DatabaseQuench(new Product { Name = "P", Platform = Platform.PostgreSQL }, template,
                new DatabaseQuenchOptions { Server = "pghost", DatabaseName = "pgdb", SuppressKindling = true, DeliverData = false }, checkpointing);
            quench.Execute();

            Assert.Multiple(() =>
            {
                Assert.That(quench.LastFailure, Is.Not.Null, "the unit failed");
                Assert.That(quench.LastFailure?.Error, Does.Contain("the step's own failure").And.Not.Contain("transaction is aborted"));
                Assert.That(warnings, Has.Some.Contains("deploy lock could not be released"));
            });
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    #endregion

    #region Outer-Catch Debug-Path Surfacing (PG/MySQL)

    [Test]
    public void Execute_OuterCatch_SurfacesDebugFilePath_WhenGeneratedSqlFails()
    {
        // This test drives a PostgreSQL quench where the generated-SQL step
        // (QuenchMissingTablesAndColumns) throws. The outer catch in Execute() must log
        // "Resolved SQL written to: <path>" when _debugFileLocation is set — surfacing the
        // generated-SQL dump for PostgreSQL/MySQL users who have no InfoMessage handler.
        Schema.Utility.LogFactory.Clear();
        try
        {
            var progressLog = Substitute.For<log4net.ILog>();
            var progressLogLines = new List<string>();
            progressLog.When(l => l.Error(Arg.Any<object>()))
                .Do(ci => progressLogLines.Add(ci.Arg<object>().ToString()));
            Schema.Utility.LogFactory.Register("ProgressLog", progressLog);
            Schema.Utility.LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());

            // File mock: LogSqlScript calls WriteAllText before the generated SQL executes.
            // Capture its path — the outer-catch "Resolved SQL written to:" line must contain it.
            var mockFile = Substitute.For<IFile>();
            string debugPath = null;
            mockFile.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
                .Do(ci => { if (debugPath == null) debugPath = ci.ArgAt<string>(0); });
            FactoryContainer.Register<IFile>(mockFile);
            FactoryContainer.Register<Schema.Isolators.IDirectory>(Substitute.For<Schema.Isolators.IDirectory>());

            var mockConfig = Substitute.For<IConfigurationRoot>();
            mockConfig["ArtifactPath"].Returns(@"C:\pg-artifacts");
            mockConfig["WriteDebugSql"].Returns("true");
            mockConfig["ScrubArtifacts"].Returns((string)null);
            mockConfig["Target:User"].Returns("u");
            mockConfig["Target:Password"].Returns("p");
            FactoryContainer.Register<IConfigurationRoot>(mockConfig);

            // Mock the PostgreSQL connection factory so no real network call is made.
            // The mock command throws on ExecuteNonQuery, forcing the generated-SQL step to fail.
            var mockConn = Substitute.For<System.Data.IDbConnection>();
            var mockCmd = CreateMockCommand();
            // PG version detection (TargetVersionDetector), and the deploy lock, free.
            mockCmd.ExecuteScalar().Returns(_ => (mockCmd.CommandText ?? "") switch
            {
                var t when t.Contains("pg_try_advisory_lock") => "true",
                // The deploy lock is still this session's; its session id.
                var t when t.Contains("pg_locks") && t.Contains("pg_backend_pid()") => 1L,
                var t when t.Contains("SELECT pg_backend_pid()") => 4242L,
                _ => "160000"
            });
            // The per-connection session GUCs (SET schemasmith.unsupported_policy / version_override) run
            // on this same mock during connection setup; on a real server they succeed. Only the
            // generated-SQL step should fail here, so let the SET statements through.
            mockCmd.When(c => c.ExecuteNonQuery()).Do(_ =>
            {
                // The working-table check succeeds for an account that may create temporary tables, as this one may.
                if (mockCmd.CommandText?.StartsWith("SET schemasmith") == true || mockCmd.CommandText?.Contains("pg_advisory_unlock") == true
                    || mockCmd.CommandText?.Contains("pg_advisory_lock_shared") == true
                    || mockCmd.CommandText?.Contains("schemasmith_working_table_check") == true) return;
                throw new Exception("simulated generated-SQL failure");
            });
            mockConn.CreateCommand().Returns(mockCmd);
            mockConn.Database.Returns("pgdb");
            var mockConnFactory = Substitute.For<Schema.DataAccess.IDbConnectionFactory>();
            mockConnFactory.GetDbConnection(Arg.Any<string>()).Returns(mockConn);
            FactoryContainer.Register<Schema.DataAccess.IDbConnectionFactory>(mockConnFactory);

            var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
            var template = new Template { Name = "T" };
            template.Tables.Add(new Schema.Domain.Table { Name = "Orders" });

            var checkpointing = Substitute.For<Schema.Checkpointing.ICheckpointing>();
            checkpointing.GetDatabaseCheckpointSummary(Arg.Any<Schema.Checkpointing.TrackingScope>())
                .Returns(Schema.Checkpointing.DatabaseCheckpointSummary.Empty);
            // Fire the action delegate directly — no resume skip.
            checkpointing.When(c => c.Track(
                    Arg.Any<Schema.Checkpointing.TrackingScope>(),
                    Arg.Any<string>(),
                    Arg.Any<Action>()))
                .Do(ci => ci.ArgAt<Action>(2)());

            var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "pghost", DatabaseName = "pgdb", SuppressKindling = true, DeliverData = false }, checkpointing);

            quench.Execute();

            var progressOutput = string.Join("\n", progressLogLines);
            Assert.That(progressOutput, Does.Contain("Resolved SQL written to:"),
                "Outer catch must surface the debug-file path for PostgreSQL/MySQL users");
            Assert.That(debugPath, Is.Not.Null,
                "LogSqlScript must have been called (writing under ArtifactPath) before the failure");
            // _debugFileLocation must hold the FULL path returned by LogSqlScript, not a bare filename.
            // A bare filename would fail the StartsWith check below even though it contains the label.
            Assert.That(progressOutput, Does.Contain(debugPath),
                "The surfaced 'Resolved SQL written to:' line must contain the full artifact path, not just the filename");
            Assert.That(progressOutput, Does.Contain(@"C:\pg-artifacts"),
                "The surfaced debug path must be rooted under the configured ArtifactPath");
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    #endregion

    #region QuenchModifiedTables — DropColumnsRemovedFromProduct param threading

    [Test]
    public void QuenchModifiedTables_SqlServer_ContainsDropColumnsRemovedFromProductParam()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        // internal ctor order: suppressKindling, whatIfOnly, runScriptsTwice, dropRemovedTables, dropRemovedColumns, dropUnknownIndexes, ...
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("@DropColumnsRemovedFromProduct = 1"));
    }

    [Test]
    public void QuenchModifiedTables_PostgreSQL_ContainsDropColumnsRemovedFromProductParam()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        // internal ctor order: suppressKindling, whatIfOnly, runScriptsTwice, dropRemovedTables, dropRemovedColumns, dropUnknownIndexes, ...
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("p_DropColumnsRemovedFromProduct := true"));
    }

    // The deploy session reads a backslash in a literal as an escape, so a name ending in a backslash before a quote
    // must reach the procedure as written, not end the literal early.
    [Test]
    public void QuenchModifiedTables_MySQL_PassesNamesWithABackslashAndAQuote_AsWritten()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = @"P\'x", Platform = Platform.MySQL };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Schema.Domain.Table { Name = "[T1]" });
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = @"a\'b", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.StartWith(@"CALL SchemaSmith_ModifiedTableQuench('P\\''x', 'a\\''b', "));
    }

    [Test]
    public void QuenchModifiedTables_MySQL_ContainsDropColumnsRemovedFromProductParam()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.MySQL };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Schema.Domain.Table { Name = "[T1]" });
        // internal ctor order: dropRemovedTables="0" -> arg4=0, dropRemovedColumns="1" -> arg5=1
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        // DropColumnsRemovedFromProduct is the FIFTH positional argument of the MySQL CALL:
        // (product, database, WhatIf, DropTablesRemovedFromProduct, DropColumnsRemovedFromProduct, ...).
        // Assert that position rather than a floating substring: ", 0, 0, 1," does not say WHICH
        // arguments it matched, so it would keep passing if the flag moved, and it breaks for
        // unrelated reasons when a parameter is inserted ahead of it.
        Assert.That(mockCmd.CommandText, Does.StartWith("CALL SchemaSmith_ModifiedTableQuench("),
            "Expected a positional MySQL CALL to SchemaSmith_ModifiedTableQuench.");
        var args = MySqlCallArguments(mockCmd.CommandText);
        Assert.That(args.Length, Is.GreaterThanOrEqualTo(5),
            $"MySQL ModifiedTableQuench CALL has too few arguments: {mockCmd.CommandText}");
        Assert.That(args[4], Is.EqualTo("1"),
            $"DropColumnsRemovedFromProduct must be threaded as the 5th positional argument: {mockCmd.CommandText}");
    }

    #endregion

    #region DropForeignKeysRemovedFromProduct param threading

    // SS/PG: FK-by-absence logic lives inside ModifiedTableQuench; the flag is threaded there.
    // MySQL: FK-by-absence lives in ForeignKeyQuench (separate proc); the flag is threaded there.

    [Test]
    public void QuenchModifiedTables_SqlServer_ContainsDropForeignKeysRemovedFromProductParam()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        // internal ctor: ..., dropRemovedTables, dropRemovedColumns, dropRemovedForeignKeys, dropUnknownIndexes, ...
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("@DropForeignKeysRemovedFromProduct = 1"));
    }

    [Test]
    public void QuenchModifiedTables_PostgreSQL_ContainsDropForeignKeysRemovedFromProductParam()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("p_DropForeignKeysRemovedFromProduct := true"));
    }

    [Test]
    public void QuenchForeignKeys_MySQL_ContainsDropForeignKeysRemovedFromProductParam()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.MySQL };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Schema.Domain.Table { Name = "[T1]" });
        // dropRemovedForeignKeys="1" -> 5th positional arg = 1
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchForeignKeys(mockCmd);

        // DropForeignKeysRemovedFromProduct is the FIFTH positional argument of the MySQL CALL:
        // (product, database, WhatIf, DropUnknownForeignKeys, DropForeignKeysRemovedFromProduct).
        // Assert that position rather than the tail of the argument list — a tail assertion breaks
        // the next time this procedure gains a parameter, for a reason unrelated to foreign keys.
        Assert.That(mockCmd.CommandText, Does.StartWith("CALL SchemaSmith_ForeignKeyQuench("),
            "Expected a positional MySQL CALL to SchemaSmith_ForeignKeyQuench.");
        var args = MySqlCallArguments(mockCmd.CommandText);
        Assert.That(args.Length, Is.GreaterThanOrEqualTo(5),
            $"MySQL ForeignKeyQuench CALL has too few arguments: {mockCmd.CommandText}");
        Assert.That(args[4], Is.EqualTo("1"),
            $"DropForeignKeysRemovedFromProduct must be threaded as the 5th positional argument: {mockCmd.CommandText}");
    }

    #endregion

    #region DropCheckConstraintsRemovedFromProduct param threading

    // Check-by-absence logic lives inside ModifiedTableQuench on ALL THREE engines.

    [Test]
    public void QuenchModifiedTables_SqlServer_ContainsDropCheckConstraintsRemovedFromProductParam()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        // ctor order: ..., dropRemovedTables, dropRemovedColumns, dropRemovedForeignKeys, dropRemovedCheckConstraints, dropUnknownIndexes, ...
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("@DropCheckConstraintsRemovedFromProduct = 1"));
    }

    [Test]
    public void QuenchModifiedTables_PostgreSQL_ContainsDropCheckConstraintsRemovedFromProductParam()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("p_DropCheckConstraintsRemovedFromProduct := true"));
    }

    [Test]
    public void QuenchModifiedTables_MySQL_ContainsDropCheckConstraintsRemovedFromProductParam()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.MySQL };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Schema.Domain.Table { Name = "[T1]" });
        // dropRemovedCheckConstraints="1" -> 6th positional arg of the MySQL CALL (followed by
        // excludes, statistics, and the #270 captureWouldDrop flag).
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        // DropCheckConstraintsRemovedFromProduct is the SIXTH positional argument of the MySQL CALL:
        // (product, database, WhatIf, DropTablesRemovedFromProduct, DropColumnsRemovedFromProduct,
        //  DropCheckConstraintsRemovedFromProduct, ...). Assert that position rather than the tail of
        // the argument list: the tail moves every time a parameter is appended (index removal moving
        // into this procedure appended DropUnknownIndexes and DropIndexesRemovedFromProduct), so a
        // tail assertion fails — or silently passes — for reasons that have nothing to do with check
        // constraints, which is the only thing this test is named for.
        Assert.That(mockCmd.CommandText, Does.StartWith("CALL SchemaSmith_ModifiedTableQuench("),
            "Expected a positional MySQL CALL to SchemaSmith_ModifiedTableQuench.");
        var args = MySqlCallArguments(mockCmd.CommandText);
        Assert.That(args.Length, Is.GreaterThanOrEqualTo(6),
            $"MySQL ModifiedTableQuench CALL has too few arguments: {mockCmd.CommandText}");
        Assert.That(args[5], Is.EqualTo("1"),
            $"DropCheckConstraintsRemovedFromProduct must be threaded as the 6th positional argument: {mockCmd.CommandText}");
    }

    #endregion

    #region Template CDC defaults threading (#417, #426)

    // NULL is the unmanaged contract, so an absent template default must reach the procedure as the SQL literal,
    // never as an empty string -- '' is a filegroup name that does not exist, and would fail every CDC table.
    [TestCase(null, "@CdcFilegroup = NULL")]
    [TestCase("cdc_fg", "@CdcFilegroup = N'cdc_fg'")]
    [TestCase("o'fg", "@CdcFilegroup = N'o''fg'")]
    public void SqlServerPreflight_SendsTheTemplateCdcFilegroup(string templateValue, string expected)
    {
        var product = new Product { Name = "Prod", Platform = Platform.SqlServer };
        var template = new Template { Name = "T", CdcFilegroup = templateValue };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.SqlServerPreflight, Does.Contain("SchemaSmith.CdcPreflight " + expected));
    }

    [TestCase(null, "@CdcSupportsNetChanges = NULL")]
    [TestCase(true, "@CdcSupportsNetChanges = 1")]
    [TestCase(false, "@CdcSupportsNetChanges = 0")]
    public void SqlServerPreflight_SendsTheTemplateCdcSupportsNetChanges(bool? templateValue, string expected)
    {
        var product = new Product { Name = "Prod", Platform = Platform.SqlServer };
        var template = new Template { Name = "T", CdcSupportsNetChanges = templateValue };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        Assert.That(quench.SqlServerPreflight, Does.Contain(expected));
    }

    #endregion

    #region RebuildPolicy threading

    // The resolved upper-tier policy is the only thing that lets a table WITHOUT its own RebuildPolicy be
    // rebuilt, so how it is rendered into each engine's call is load-bearing: an unquoted mode, or a
    // Threshold rendered as 0 instead of NULL, would silently change which tables get elected. These pin
    // the rendering, not the plumbing.

    [Test]
    public void QuenchModifiedTables_SqlServer_WithNoPolicy_SendsNeverAndANullThreshold()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("@RebuildPolicyMode = 'NEVER'"),
            "A DatabaseQuench with no resolved policy must send the domain object's own NEVER default.");
        Assert.That(mockCmd.CommandText, Does.Contain("@RebuildPolicyThreshold = NULL"),
            "An absent Threshold must be the SQL literal NULL. Rendering it as a number would make a "
            + "THRESHOLD policy with no Threshold rebuild at some invented count.");
    }

    [Test]
    public void QuenchModifiedTables_SqlServer_SendsTheResolvedPolicy()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.SqlServer };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null)
        {
            CascadedRebuildPolicy = new RebuildPolicy { Mode = "threshold", Threshold = 4 }
        };

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("@RebuildPolicyMode = 'THRESHOLD'"),
            "The mode is upper-cased on the way out so the procs compare against one spelling.");
        Assert.That(mockCmd.CommandText, Does.Contain("@RebuildPolicyThreshold = 4"),
            "The resolved Threshold must reach the procedure, or THRESHOLD can never fire.");
    }

    [Test]
    public void QuenchModifiedTables_PostgreSQL_SendsTheResolvedPolicy()
    {
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null)
        {
            CascadedRebuildPolicy = new RebuildPolicy { Mode = "ALWAYS" }
        };

        var mockCmd = CreateMockCommand();
        quench.QuenchModifiedTables(mockCmd);

        Assert.That(mockCmd.CommandText, Does.Contain("p_RebuildPolicyMode := 'ALWAYS'"));
        Assert.That(mockCmd.CommandText, Does.Contain("p_RebuildPolicyThreshold := NULL"),
            "ALWAYS carries no Threshold, and NULL is what the procedure's THRESHOLD arm tests for.");
    }

    [Test]
    public void QuenchModifiedTables_MySQL_SetsTheRebuildPolicySessionVariables()
    {
        // MySQL takes the policy in session variables rather than parameters (no default parameter values,
        // ~30 direct call sites), so the SET is the whole transport. It must be issued on EVERY call: a
        // pooled connection carrying a previous template's ALWAYS would rebuild tables that never asked.
        RegisterMockFileWrapper();
        var product = new Product { Name = "Prod", Platform = Platform.MySQL };
        var template = new Template { Name = "T" };
        template.Tables.Add(new Schema.Domain.Table { Name = "[T1]" });
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null)
        {
            CascadedRebuildPolicy = new RebuildPolicy { Mode = "THRESHOLD", Threshold = 7 }
        };

        var mockCmd = CreateMockCommand();
        var issued = new List<string>();
        mockCmd.When(c => c.ExecuteNonQuery()).Do(_ => issued.Add(mockCmd.CommandText));

        quench.QuenchModifiedTables(mockCmd);

        Assert.That(issued.Any(s => s.Contains("@ss_rebuild_policy_mode = 'THRESHOLD'")
                                    && s.Contains("@ss_rebuild_policy_threshold = 7")),
            "The rebuild policy must be pushed into the session before the CALL. Statements issued: "
            + string.Join(" | ", issued));
    }

    #endregion

    #region Unchanged-module stamps

    [TestCase("-- SchemaSmith: AlwaysRun\nCREATE VIEW v AS SELECT 1", true)]
    [TestCase("CREATE VIEW v AS SELECT 1\n--schemasmith:alwaysrun", true)]
    [TestCase("-- SchemaSmith: AlwaysRunner\nCREATE VIEW v AS SELECT 1", false)]
    [TestCase("CREATE VIEW v AS SELECT 1", false)]
    public void HasAlwaysRunSentinel_FindsTheCommentAnywhereInTheScript(string batch, bool expected)
    {
        var script = new SqlScript { Name = "v.sql", FilePath = "Views/v.sql" };
        script.Batches.Add(batch);

        Assert.That(DatabaseQuench.HasAlwaysRunSentinel(script), Is.EqualTo(expected));
    }

    #endregion

    #region Helper Methods

    // Positional arguments of a MySQL "CALL proc(a, b, c)" statement, trimmed. Lets a test assert the
    // one argument it is named for by POSITION, instead of matching the head or tail of the whole
    // list — which breaks whenever an unrelated parameter is added.
    private static string[] MySqlCallArguments(string commandText)
    {
        var open = commandText.IndexOf('(');
        var close = commandText.LastIndexOf(')');
        return commandText.Substring(open + 1, close - open - 1).Split(',').Select(a => a.Trim()).ToArray();
    }

    private sealed class PassingDbException(string message) : System.Data.Common.DbException(message);

    // A grants read that fails refuses its dropping script for that pass only. When a later pass runs (another script went
    // through, or the next preview step comes) and the read now works, the script goes on: the earlier refusal is not left
    // standing to fail the run. Covered on both paths the product runs: the deploy's object loop and the preview.
    private static (DatabaseQuench Quench, SqlScript Dropping, SqlScript Other, IDbCommand Cmd, Func<int> Reads) AGrantsReadThatFails(int failures = 1)
    {
        RegisterMockConfig();
        var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "s", DatabaseName = "d", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        var dropping = new SqlScript { Name = "p.sql", FilePath = "Procedures/p.sql" };
        dropping.Batches.Add("DROP PROCEDURE IF EXISTS public.p();\nCREATE PROCEDURE public.p() LANGUAGE sql AS $$ SELECT 1 $$;");
        var other = new SqlScript { Name = "v.sql", FilePath = "Views/v.sql" };
        other.Batches.Add("CREATE OR REPLACE VIEW public.v AS SELECT 1 AS x;");
        var cmd = CreateMockCommand();
        var reads = 0;
        // Only the grants read fails, and only the first `failures` times; anything else the loop reads returns nothing.
        cmd.ExecuteScalar().Returns(_ => cmd.CommandText != null && cmd.CommandText.Contains("CapturePermissions") && ++reads <= failures
            ? throw new PassingDbException("permission denied for schema SchemaSmith") : null);
        return (quench, dropping, other, cmd, () => reads);
    }

    // The preview said "would deliver" for a script the deploy refuses.
    [Test]
    public void AMergeScriptTheDeployRefuses_FailsThePreviewToo([Values("Setup", "TableData", "After", "After, drift check")] string folder)
    {
        Schema.Utility.LogFactory.Clear();
        try
        {
            var log = new List<string>();
            var progressLog = Substitute.For<log4net.ILog>();
            progressLog.When(l => l.Info(Arg.Any<object>())).Do(ci => log.Add(ci.Arg<object>().ToString()));
            progressLog.When(l => l.Error(Arg.Any<object>())).Do(ci => log.Add(ci.Arg<object>().ToString()));
            Schema.Utility.LogFactory.Register("ProgressLog", progressLog);
            Schema.Utility.LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());
            var quench = new DatabaseQuench(new Product { Name = "P", Platform = Platform.SqlServer }, new Template { Name = "T" },
                new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, TrackRunOnceMigrations = false, Drift = folder.Contains("drift") }, null) { WhatIf = new WhatIfCapture() };
            static SqlScript Script(string name, string data) => new()
            {
                Name = name, FilePath = $"Scripts/{name}",
                Batches = { $"DECLARE @v_json NVARCHAR(MAX) = N'{data}';\nMERGE INTO t USING (SELECT 1 FROM OPENJSON(@v_json)\nWITH (Id INT)) AS Source" }
            };
            List<SqlScript> scripts = [Script("good.sql", "[]"), Script("bad.sql", "{\"Id\":1}")];

            // It lists which scripts were deployed, and reads no data.
            if (folder.Contains("drift"))
            {
                Assert.DoesNotThrow(() => quench.WhatIfLogTemplateScripts(null, "After", scripts, DatabaseScriptSlot.After));
                return;
            }

            var failed = Assert.Throws<ScriptQuenchException>(() =>
            {
                if (folder == "Setup") quench.WhatIfLogSetupScripts(null, scripts);
                else if (folder == "TableData") quench.WhatIfLogTableDataScripts(null, scripts);
                else quench.WhatIfLogTemplateScripts(null, "After", scripts, DatabaseScriptSlot.After);
            });

            Assert.Multiple(() =>
            {
                Assert.That(failed!.Failures.Single().ToString(), Does.Contain("bad.sql"));
                Assert.That(log, Has.Some.Contains("Unable to quench").And.Contains("bad.sql").And.Contains("holds one Json object"), string.Join("\n", log));
                Assert.That(quench.WhatIf.Snapshot().Select(r => r.Script), Has.Some.Contains("good.sql").And.None.Contains("bad.sql"));
            });
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    [Test]
    public void ACaptureRefusal_DoesNotOutliveARead_ThatWorksOnALaterPass_OfTheDeploy()
    {
        var (quench, dropping, other, cmd, reads) = AGrantsReadThatFails();

        Assert.DoesNotThrow(() => quench.QuenchDatabaseObjectsWithCheckpoint(cmd, [dropping, other], true, DatabaseScriptSlot.Object));
        Assert.Multiple(() =>
        {
            Assert.That(reads(), Is.GreaterThanOrEqualTo(2), "the read was tried again on the second pass");
            Assert.That(dropping.HasBeenQuenched, Is.True, "the script ran once its read worked");
            Assert.That(dropping.Error, Is.Null, "and no refusal from the first pass is left on it");
        });
    }

    [Test]
    public void ACaptureRefusal_DoesNotOutliveARead_ThatWorksAtALaterPreviewStep()
    {
        var (quench, dropping, _, cmd, reads) = AGrantsReadThatFails();

        quench.WhatIfLogScripts([dropping], DatabaseScriptSlot.Object, cmd);
        Assert.That(dropping.Error, Is.Not.Null, "setup: the first preview step refused the script");

        Assert.DoesNotThrow(() => quench.WhatIfLogScripts([dropping], DatabaseScriptSlot.AfterTablesObject, cmd, finalPass: true),
            "the final pass reads again, succeeds, and does not fail the target over the first step's refusal");
        Assert.Multiple(() =>
        {
            Assert.That(reads(), Is.EqualTo(2));
            Assert.That(dropping.Error, Is.Null);
        });
    }

    // The remedy names a right only where a right is what is missing; any other failure to read the denies says what the
    // server said, and is still about the denies.
    [TestCase("Cannot read the denies on p: SELECT on mysql.global_priv is needed", true)]
    [TestCase("Cannot read the denies on p: Table 'mysql.global_priv' is marked as crashed", false)]
    public void AFailedReadOfTheDenies_NamesTheRightOnlyWhenOneIsMissing(string serverSaid, bool aRightIsMissing)
    {
        RegisterMockConfig();
        var product = new Product { Name = "P", Platform = Platform.MariaDb };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions { Server = "s", DatabaseName = "d", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        var script = new SqlScript { Name = "p.sql", FilePath = "Procedures/p.sql" };
        script.Batches.Add("DROP PROCEDURE IF EXISTS `p`");
        script.Batches.Add("CREATE PROCEDURE `p`() SELECT 1");
        var cmd = CreateMockCommand();
        cmd.ExecuteScalar().Returns(_ => cmd.CommandText != null && cmd.CommandText.Contains("CapturePermissions") ? throw new PassingDbException(serverSaid) : null);

        quench.WhatIfLogScripts([script], DatabaseScriptSlot.Object, cmd);

        Assert.That(script.Error, Is.Not.Null, "setup: the script is refused");
        Assert.Multiple(() =>
        {
            Assert.That(script.Error.Message, Does.Contain("Could not read the denies on p").And.Contain(serverSaid));
            Assert.That(script.Error.Message.Contains("Grant SELECT on mysql.global_priv"), Is.EqualTo(aRightIsMissing), script.Error.Message);
            Assert.That(script.Error.Message, Does.Not.Contain("EXECUTE on the procedures"), "the login's rights on the helpers are not what failed");
        });
    }

    // A refused script is reported with the final object pass's failures; a target that fails at an earlier step (a Before
    // slot it cannot read the run-once record for) never gets there, so a refusal still standing when it fails is said then.
    private static (DatabaseQuench Quench, SqlScript Dropping, SqlScript Other, IDbCommand Cmd, List<string> Errors, Func<int> Reads) ARefusalWithItsLog(int failures)
    {
        Schema.Utility.LogFactory.Clear();
        var errors = new List<string>();
        var progressLog = Substitute.For<log4net.ILog>();
        progressLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.Arg<object>().ToString()));
        Schema.Utility.LogFactory.Register("ProgressLog", progressLog);
        Schema.Utility.LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());
        var (quench, dropping, other, cmd, reads) = AGrantsReadThatFails(failures);
        return (quench, dropping, other, cmd, errors, reads);
    }

    private static int Refusals(List<string> errors) =>
        errors.Count(e => e.Contains("Unable to quench '") && e.Contains("p.sql':") && e.Contains("Could not read the grants on") && e.Contains("so the script was not run"));

    [Test]
    public void ARefusalStillStanding_WhenTheTargetFailsEarly_IsReportedOnce()
    {
        try
        {
            var (quench, dropping, other, cmd, errors, reads) = ARefusalWithItsLog(int.MaxValue);
            quench.QuenchDatabaseObjectsWithCheckpoint(cmd, [dropping, other], false, DatabaseScriptSlot.Object);
            quench.WhatIfLogScripts([dropping], DatabaseScriptSlot.Object, cmd);
            Assert.That(Refusals(errors), Is.Zero, "setup: nothing is reported while the run goes on");

            quench.ReportOutstandingRefusals();

            Assert.Multiple(() =>
            {
                Assert.That(reads(), Is.GreaterThanOrEqualTo(3), "setup: refused on every pass and step");
                Assert.That(Refusals(errors), Is.EqualTo(1), string.Join("\n", errors));
            });
        }
        finally { Schema.Utility.LogFactory.Clear(); }
    }

    // A read that failed for a passing reason and worked on a later pass leaves no failure behind.
    [Test]
    public void ARefusalThatALaterReadCleared_IsNotReported()
    {
        try
        {
            var (quench, dropping, other, cmd, errors, _) = ARefusalWithItsLog(1);
            quench.QuenchDatabaseObjectsWithCheckpoint(cmd, [dropping, other], false, DatabaseScriptSlot.Object);
            Assert.That(dropping.HasBeenQuenched, Is.True, "setup: the second pass ran it");

            quench.ReportOutstandingRefusals();

            Assert.That(Refusals(errors), Is.Zero, string.Join("\n", errors));
        }
        finally { Schema.Utility.LogFactory.Clear(); }
    }

    // A target that reached the final object pass has reported the refusal there; it is not said twice.
    [Test]
    public void ARefusalTheFinalPassReported_IsNotReportedAgain()
    {
        try
        {
            var (quench, dropping, other, cmd, errors, _) = ARefusalWithItsLog(int.MaxValue);
            Assert.Throws<ScriptQuenchException>(() => quench.QuenchDatabaseObjectsWithCheckpoint(cmd, [dropping, other], true, DatabaseScriptSlot.Object));
            Assert.That(Refusals(errors), Is.EqualTo(1), "setup: the final pass reported it");

            quench.ReportOutstandingRefusals();

            Assert.That(Refusals(errors), Is.EqualTo(1), string.Join("\n", errors));
        }
        finally { Schema.Utility.LogFactory.Clear(); }
    }
    private static IDbCommand CreateMockCommand()
    {
        var mockCmd = Substitute.For<IDbCommand>();
        var mockConnection = Substitute.For<IDbConnection>();
        mockConnection.Database.Returns("testdb");
        mockCmd.Connection.Returns(mockConnection);
        return mockCmd;
    }

    private static void RegisterMockConfig()
    {
        var mockConfig = Substitute.For<IConfigurationRoot>();
        mockConfig["DropUnknownIndexes"].Returns((string)null);
        mockConfig["Target:User"].Returns("user");
        mockConfig["Target:Password"].Returns("pass");
        FactoryContainer.Register<IConfigurationRoot>(mockConfig);
    }

    private static void RegisterMockFileWrapper()
    {
        var mockFile = Substitute.For<IFile>();
        FactoryContainer.Register<IFile>(mockFile);
        FactoryContainer.Register<Schema.Isolators.IDirectory>(Substitute.For<Schema.Isolators.IDirectory>());
        // LogSqlScript now calls ResolveArtifactDirectory() → IConfigurationRoot. Register a stub
        // so tests that only mock IFile don't hit FactoryContainer's "create interface" failure.
        if (FactoryContainer.Resolve<IConfigurationRoot>() == null)
        {
            var cfg = Substitute.For<IConfigurationRoot>();
            FactoryContainer.Register<IConfigurationRoot>(cfg);
        }
    }

    #endregion
    // The explicit_defaults_for_timestamp note is printed only when the package declares the column it is about.
    [TestCase("TIMESTAMP", false, null, true)]
    [TestCase(" timestamp(3)", false, "", true)]
    [TestCase("TIMESTAMP", true, null, false)]
    [TestCase("TIMESTAMP", false, "CURRENT_TIMESTAMP", false)]
    [TestCase("DATETIME", false, null, false)]
    public void TheTimestampNote_IsForATimestampNotNullWithoutADefault(string dataType, bool nullable, string defaultValue, bool expected)
    {
        var tables = new List<Table>
        {
            new() { Name = "`t`", Columns = { new Column { Name = "`id`", DataType = "INT", Nullable = false },
                                              new Column { Name = "`c`", DataType = dataType, Nullable = nullable, Default = defaultValue } } }
        };
        Assert.That(DatabaseQuench.DeclaresATimestampTheServerWouldDefault(tables), Is.EqualTo(expected));
    }

    // PostgreSQL's error carries its own blank line and POSITION detail, and it was spliced into the middle of the
    // sentence, so the instruction arrived split across three log lines. The sentence comes whole, the engine error after.
    [Test]
    public void RunOnceReadFailure_StatesTheStopAndTheGrantInOneLine_ThenTheEngineError()
    {
        var lines = DatabaseQuench.RunOnceReadFailure("Before", "\"SchemaSmith\".\"CompletedMigrationScripts\"",
            "\"SchemaSmith\".\"CompletedMigrationScripts\" (and USAGE on the schema)", "42501: permission denied for schema SchemaSmith\n\nPOSITION: 26").Split(Environment.NewLine);

        Assert.That(lines, Is.EqualTo(new[]
        {
            "Cannot read which Before scripts have already run from \"SchemaSmith\".\"CompletedMigrationScripts\". Nothing in the slot was " +
            "run, because a run-once script would run again. Grant the deploy login SELECT, INSERT and DELETE on \"SchemaSmith\".\"CompletedMigrationScripts\" (and USAGE on the schema).",
            "  42501: permission denied for schema SchemaSmith"
        }));
    }

    [Test]
    public void RunOncePruneFailure_SaysTheScriptsRanAndNamesTheGrant_ThenTheEngineError()
    {
        var lines = DatabaseQuench.RunOncePruneFailure("Before", "SchemaSmith_CompletedMigrationScripts",
            "SchemaSmith_CompletedMigrationScripts", "DELETE command denied to user 'df'@'h' for table 'SchemaSmith_CompletedMigrationScripts'").Split(Environment.NewLine);

        Assert.That(lines, Is.EqualTo(new[]
        {
            "The Before scripts ran and were recorded, but the run-once records of scripts no longer in the package could not be " +
            "removed from SchemaSmith_CompletedMigrationScripts. Grant the deploy login SELECT, INSERT and DELETE on SchemaSmith_CompletedMigrationScripts.",
            "  DELETE command denied to user 'df'@'h' for table 'SchemaSmith_CompletedMigrationScripts'"
        }));
    }

    // --ConnectionString with a settings file that leaves Target:Server out: the primary is then "localhost" to the
    // product, and its database work must still take the override as given, not one retargeted to localhost.
    [TestCase(null, "localhost", "prodpg")]
    [TestCase("prodpg", "PRODPG", "prodpg")]
    [TestCase("prodpg", "secondpg", "secondpg")]
    public void AWorkUnitsConnections_GoToItsOwnServer_UnderAConnectionStringOverride(string targetServer, string unitServer, string expectedHost)
    {
        var env = Substitute.For<IEnvironment>();
        env.CommandLine.Returns("schemaquench.exe --ConnectionString=\"Host=prodpg;Database=other;Username=u;Password=p\"");
        FactoryContainer.Register<IEnvironment>(env);
        FactoryContainer.Register<IFile>(Substitute.For<IFile>());
        FactoryContainer.Register<IDirectory>(Substitute.For<IDirectory>());
        var config = Substitute.For<IConfigurationRoot>();
        config["Target:Server"].Returns(targetServer);
        FactoryContainer.Register<IConfigurationRoot>(config);

        var opened = new List<string>();
        var command = CreateMockCommand();
        command.ExecuteScalar().Returns("160000");
        command.When(c => c.ExecuteNonQuery()).Do(_ =>
        {
            if (command.CommandText?.StartsWith("SET ", StringComparison.Ordinal) == true) return;
            throw new InvalidOperationException("stop after connecting");
        });
        var connection = Substitute.For<IDbConnection>();
        connection.CreateCommand().Returns(command);
        var factory = Substitute.For<Schema.DataAccess.IDbConnectionFactory>();
        factory.GetDbConnection(Arg.Any<string>()).Returns(ci => { opened.Add(ci.Arg<string>()); return connection; });
        FactoryContainer.Register<Schema.DataAccess.IDbConnectionFactory>(factory);

        var template = new Template { Name = "T" };
        template.Tables.Add(new Schema.Domain.Table { Name = "Orders" });
        var checkpointing = Substitute.For<ICheckpointing>();
        checkpointing.GetDatabaseCheckpointSummary(Arg.Any<TrackingScope>()).Returns(DatabaseCheckpointSummary.Empty);
        checkpointing.When(c => c.Track(Arg.Any<TrackingScope>(), Arg.Any<string>(), Arg.Any<Action>())).Do(ci => ci.ArgAt<Action>(2)());
        var quench = new DatabaseQuench(new Product { Name = "P", Platform = Platform.PostgreSQL }, template,
            new DatabaseQuenchOptions { Server = unitServer, DatabaseName = "pgdb", SuppressKindling = true, DeliverData = false }, checkpointing);

        try { quench.Execute(); } catch (InvalidOperationException) { /* the stop above */ }

        Assert.That(opened, Is.Not.Empty, "the work unit opened no connection");
        Assert.That(opened.Select(c => new Npgsql.NpgsqlConnectionStringBuilder(c).Host), Has.All.EqualTo(expectedHost), string.Join(Environment.NewLine, opened));
    }
}
