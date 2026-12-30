// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using Schema.Domain;

namespace SchemaTongs.UnitTests;

[TestFixture]
public class CleanupScriptGeneratorTests
{
    // A schema template's files name no schema, so the drop takes it from the source.
    [TestCase("orders.json", ScriptObjectType.None, Platform.SqlServer, "Tables", "tenant_a", "DROP TABLE IF EXISTS [tenant_a].[orders];")]
    [TestCase("orders.json", ScriptObjectType.None, Platform.PostgreSQL, "Tables", "tenant_a", "DROP TABLE IF EXISTS \"tenant_a\".\"orders\";")]
    [TestCase("orders.trg.sql", ScriptObjectType.Triggers, Platform.SqlServer, null, "tenant_a", "DROP TRIGGER IF EXISTS [tenant_a].[trg];")]
    [TestCase("orders.trg.sql", ScriptObjectType.Triggers, Platform.PostgreSQL, null, "tenant_a", "DROP TRIGGER IF EXISTS \"trg\" ON \"tenant_a\".\"orders\";")]
    [TestCase("tally(integer).sql", ScriptObjectType.Functions, Platform.PostgreSQL, null, "tenant_a", "DROP FUNCTION IF EXISTS \"tenant_a\".\"tally\"(integer);")]
    [TestCase("my.view.sql", ScriptObjectType.Views, Platform.SqlServer, null, "a.b]c", "DROP VIEW IF EXISTS [a.b]]c].[my.view];")]
    [TestCase("ddl_audit.sql", ScriptObjectType.DDLTriggers, Platform.SqlServer, null, "tenant_a", "DROP TRIGGER IF EXISTS [ddl_audit] ON DATABASE;")]
    public void GenerateDropStatement_OfASchemaTemplate_NamesTheSourceSchema(string fileName, ScriptObjectType type, Platform platform, string folder, string sourceSchema, string expected)
    {
        Assert.That(CleanupScriptGenerator.GenerateDropStatement(fileName, type, platform, folder, sourceSchema), Is.EqualTo(expected));
    }

    [Test]
    public void GenerateDropStatement_SqlServer_ViewFile_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.MyView.sql", ScriptObjectType.Views, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("DROP VIEW IF EXISTS [dbo].[MyView];"));
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_FunctionFile_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.my_func.sql", ScriptObjectType.Functions, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP FUNCTION IF EXISTS \"public\".\"my_func\";"));
    }

    [Test]
    public void GenerateDropStatement_MySQL_ViewFile_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("my_view.sql", ScriptObjectType.Views, Platform.MySQL);
        Assert.That(result, Is.EqualTo("DROP VIEW IF EXISTS `my_view`;"));
    }

    [Test]
    public void GenerateDropStatement_SqlErrorExtension_HandledSameAsSql()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.MyView.sqlerror", ScriptObjectType.Views, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("DROP VIEW IF EXISTS [dbo].[MyView];"));
    }

    [Test]
    public void GenerateDropStatement_JsonTable_SqlServer_ReturnsDropTable()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.MyTable.json", ScriptObjectType.None, Platform.SqlServer, "Tables");
        Assert.That(result, Is.EqualTo("DROP TABLE IF EXISTS [dbo].[MyTable];"));
    }

    [Test]
    public void GenerateDropStatement_JsonIndexedView_SqlServer_ReturnsDropView()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.SalesReport.json", ScriptObjectType.None, Platform.SqlServer, "Indexed Views");
        Assert.That(result, Is.EqualTo("DROP VIEW IF EXISTS [dbo].[SalesReport];"));
    }

    [Test]
    public void GenerateDropStatement_JsonMaterializedView_PostgreSQL_ReturnsDropMaterializedView()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.mv_summary.json", ScriptObjectType.None, Platform.PostgreSQL, "Materialized Views");
        Assert.That(result, Is.EqualTo("DROP MATERIALIZED VIEW IF EXISTS \"public\".\"mv_summary\";"));
    }

    [Test]
    public void GenerateDropStatement_UnexpectedFilename_ReturnsNull()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("readme.txt", ScriptObjectType.Views, Platform.SqlServer);
        Assert.That(result, Is.Null);
    }

    [Test]
    public void GenerateDropStatement_Schemas_ReturnsNull()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.sql", ScriptObjectType.Schemas, Platform.SqlServer);
        Assert.That(result, Is.Null);
    }

    [Test]
    public void GenerateDropStatement_SqlServer_Procedures_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.usp_GetData.sql", ScriptObjectType.Procedures, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("DROP PROCEDURE IF EXISTS [dbo].[usp_GetData];"));
    }

    [Test]
    public void GenerateDropStatement_SqlServer_Triggers_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.trg_Insert.sql", ScriptObjectType.Triggers, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("DROP TRIGGER IF EXISTS [dbo].[trg_Insert];"));
    }

    [Test]
    public void GenerateDropStatement_SqlServer_DDLTriggers_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("ddl_audit.sql", ScriptObjectType.DDLTriggers, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("DROP TRIGGER IF EXISTS [ddl_audit] ON DATABASE;"));
    }

    [Test]
    public void GenerateDropStatement_SqlServer_DataTypes_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.PhoneNumber.sql", ScriptObjectType.DataTypes, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("DROP TYPE IF EXISTS [dbo].[PhoneNumber];"));
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_DomainTypes_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.email_addr.sql", ScriptObjectType.DomainTypes, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP DOMAIN IF EXISTS \"public\".\"email_addr\";"));
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_EnumTypes_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.status_type.sql", ScriptObjectType.EnumTypes, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP TYPE IF EXISTS \"public\".\"status_type\";"));
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_Aggregates_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.my_agg.sql", ScriptObjectType.Aggregates, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP ROUTINE IF EXISTS \"public\".\"my_agg\";"));
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_Sequences_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.my_seq.sql", ScriptObjectType.Sequences, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP SEQUENCE IF EXISTS \"public\".\"my_seq\";"));
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_Rules_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.my_table.my_rule.sql", ScriptObjectType.Rules, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP RULE IF EXISTS \"my_rule\" ON \"public\".\"my_table\";"));
    }

    [Test]
    public void GenerateDropStatement_MySQL_Events_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("daily_cleanup.sql", ScriptObjectType.Events, Platform.MySQL);
        Assert.That(result, Is.EqualTo("DROP EVENT IF EXISTS `daily_cleanup`;"));
    }

    [Test]
    public void GenerateDropStatement_SqlServer_Sequences_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.my_seq.sql", ScriptObjectType.Sequences, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("DROP SEQUENCE IF EXISTS [dbo].[my_seq];"));
    }

    [Test]
    public void GenerateDropStatement_SqlServer_Synonyms_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.my_synonym.sql", ScriptObjectType.Synonyms, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("DROP SYNONYM IF EXISTS [dbo].[my_synonym];"));
    }

    [Test]
    public void GenerateDropStatement_MariaDb_Sequences_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("my_seq.sql", ScriptObjectType.Sequences, Platform.MariaDb);
        Assert.That(result, Is.EqualTo("DROP SEQUENCE IF EXISTS `my_seq`;"));
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_Collations_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.my_collation.sql", ScriptObjectType.Collations, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP COLLATION IF EXISTS \"public\".\"my_collation\";"));
    }

    [TestCase("app.floatrange.sql", ScriptObjectType.RangeTypes, "DROP TYPE IF EXISTS \"app\".\"floatrange\";")]
    [TestCase("app.docs.sql", ScriptObjectType.TextSearchConfigurations, "DROP TEXT SEARCH CONFIGURATION IF EXISTS \"app\".\"docs\";")]
    [TestCase("audit_ddl.sql", ScriptObjectType.EventTriggers, "DROP EVENT TRIGGER IF EXISTS \"audit_ddl\";")]
    public void GenerateDropStatement_PostgreSQL_2Point8Kinds_ReturnCorrectDrop(string file, ScriptObjectType type, string expected)
    {
        Assert.That(CleanupScriptGenerator.GenerateDropStatement(file, type, Platform.PostgreSQL), Is.EqualTo(expected));
    }

    [Test]
    public void GenerateDropStatement_MariaDb_Packages_ReturnsCorrectDrop()
    {
        Assert.That(CleanupScriptGenerator.GenerateDropStatement("pkg_ora.sql", ScriptObjectType.Packages, Platform.MariaDb), Is.EqualTo("SET @ss_saved_sql_mode = @@SESSION.sql_mode; SET SESSION sql_mode = 'ORACLE'; DROP PACKAGE IF EXISTS `pkg_ora`; SET SESSION sql_mode = @ss_saved_sql_mode;"));
    }

    // An operator's or a cast's file name cannot be turned back into the signature its DROP needs.
    [TestCase("app.===(app.cents, app.cents).sql", ScriptObjectType.Operators)]
    [TestCase("app.cents AS integer.sql", ScriptObjectType.Casts)]
    public void GenerateDropStatement_PostgreSQL_OperatorsAndCasts_WriteNoDrop(string file, ScriptObjectType type)
    {
        Assert.That(CleanupScriptGenerator.GenerateDropStatement(file, type, Platform.PostgreSQL), Is.Null);
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_Publications_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("my_pub.sql", ScriptObjectType.Publications, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP PUBLICATION IF EXISTS \"my_pub\";"));
    }

    [TestCase(ScriptObjectType.DDLTriggers, Platform.SqlServer, "DROP TRIGGER IF EXISTS [a.b] ON DATABASE;")]
    [TestCase(ScriptObjectType.FullTextCatalogs, Platform.SqlServer, "DROP FULLTEXT CATALOG [a.b];")]
    [TestCase(ScriptObjectType.FullTextStopLists, Platform.SqlServer, "DROP FULLTEXT STOPLIST [a.b];")]
    [TestCase(ScriptObjectType.Publications, Platform.PostgreSQL, "DROP PUBLICATION IF EXISTS \"a.b\";")]
    [TestCase(ScriptObjectType.EventTriggers, Platform.PostgreSQL, "DROP EVENT TRIGGER IF EXISTS \"a.b\";")]
    public void GenerateDropStatement_AKindWithNoSchema_KeepsTheDotInItsName(ScriptObjectType type, Platform platform, string expected) =>
        Assert.That(CleanupScriptGenerator.GenerateDropStatement("a.b.sql", type, platform), Does.EndWith(expected));

    [Test]
    public void GenerateDropStatement_SqlServer_FullTextCatalogs_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("SearchCatalog.sql", ScriptObjectType.FullTextCatalogs, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("IF EXISTS (SELECT * FROM sys.fulltext_catalogs WHERE QUOTENAME([name]) = N'[SearchCatalog]') DROP FULLTEXT CATALOG [SearchCatalog];"));
    }

    [Test]
    public void GenerateDropStatement_SqlServer_FullTextStopLists_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("CustomStopList.sql", ScriptObjectType.FullTextStopLists, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("IF EXISTS (SELECT * FROM sys.fulltext_stoplists WHERE QUOTENAME([name]) = N'[CustomStopList]') DROP FULLTEXT STOPLIST [CustomStopList];"));
    }

    [Test]
    public void GenerateDropStatement_SqlServer_XMLSchemaCollections_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("dbo.MyXmlSchema.sql", ScriptObjectType.XMLSchemaCollections, Platform.SqlServer);
        Assert.That(result, Is.EqualTo("IF EXISTS (SELECT * FROM sys.xml_schema_collections WHERE QUOTENAME(SCHEMA_NAME([schema_id])) + '.' + QUOTENAME([name]) = N'[dbo].[MyXmlSchema]') DROP XML SCHEMA COLLECTION [dbo].[MyXmlSchema];"));
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_TriggerFunctions_ReturnsDropFunction()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.trg_func.sql", ScriptObjectType.TriggerFunctions, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP FUNCTION IF EXISTS \"public\".\"trg_func\";"));
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_WindowFunctions_ReturnsDropFunction()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.win_func.sql", ScriptObjectType.WindowFunctions, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP FUNCTION IF EXISTS \"public\".\"win_func\";"));
    }

    [Test]
    public void GenerateDropStatement_PostgreSQL_CompositeTypes_ReturnsDropType()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("public.address_type.sql", ScriptObjectType.CompositeTypes, Platform.PostgreSQL);
        Assert.That(result, Is.EqualTo("DROP TYPE IF EXISTS \"public\".\"address_type\";"));
    }

    [Test]
    public void GenerateDropStatement_MySQL_Table_Json_ReturnsCorrectDrop()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("customers.json", ScriptObjectType.None, Platform.MySQL, "Tables");
        Assert.That(result, Is.EqualTo("DROP TABLE IF EXISTS `customers`;"));
    }

    [Test]
    public void GenerateSummaryHeader_ReturnsFormattedHeader()
    {
        var header = CleanupScriptGenerator.GenerateSummaryHeader(5);
        Assert.That(header, Does.StartWith("-- 5 orphaned objects detected during extraction on "));
        Assert.That(header, Does.Match(@"-- 5 orphaned objects detected during extraction on \d{4}-\d{2}-\d{2}"));
    }

    [Test]
    public void GenerateCleanupScript_ProducesCompleteScript()
    {
        var files = new List<string>
        {
            "dbo.OldView.sql",
            "dbo.LegacyProc.sql"
        };

        var result = CleanupScriptGenerator.GenerateCleanupScript(files, ScriptObjectType.Views, Platform.SqlServer);

        Assert.That(result, Does.Contain("-- 2 orphaned objects detected during extraction on"));
        Assert.That(result, Does.Contain("DROP VIEW IF EXISTS [dbo].[OldView];"));
        Assert.That(result, Does.Contain("DROP VIEW IF EXISTS [dbo].[LegacyProc];"));
    }

    [Test]
    public void GenerateCleanupScript_SkipsUnparsableFiles_IncludesRest()
    {
        var files = new List<string>
        {
            "dbo.GoodView.sql",
            "readme.txt",
            "dbo.AnotherView.sql"
        };

        var result = CleanupScriptGenerator.GenerateCleanupScript(files, ScriptObjectType.Views, Platform.SqlServer);

        Assert.That(result, Does.Contain("DROP VIEW IF EXISTS [dbo].[GoodView];"));
        Assert.That(result, Does.Contain("DROP VIEW IF EXISTS [dbo].[AnotherView];"));
        Assert.That(result, Does.Not.Contain("readme"));
    }

    [Test]
    public void GenerateCleanupScript_JsonFolder_ProducesCorrectStatements()
    {
        var files = new List<string>
        {
            "dbo.Orders.json",
            "dbo.Customers.json"
        };

        var result = CleanupScriptGenerator.GenerateCleanupScript(files, ScriptObjectType.None, Platform.SqlServer, "Tables");

        Assert.That(result, Does.Contain("DROP TABLE IF EXISTS [dbo].[Orders];"));
        Assert.That(result, Does.Contain("DROP TABLE IF EXISTS [dbo].[Customers];"));
    }

    [Test]
    public void GenerateDropStatement_NoneWithoutFolder_ReturnsNull()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("something.sql", ScriptObjectType.None, Platform.SqlServer);
        Assert.That(result, Is.Null);
    }

    [Test]
    public void GenerateDropStatement_NoneWithUnknownFolder_ReturnsNull()
    {
        var result = CleanupScriptGenerator.GenerateDropStatement("something.sql", ScriptObjectType.None, Platform.SqlServer, "Before Scripts");
        Assert.That(result, Is.Null);
    }

    // The file name is the name as FileNameEncoder wrote it, and the drop names the object the file was written for.
    [TestCase("dbo.a]b'c%2Fd.sql", ScriptObjectType.Views, Platform.SqlServer, "DROP VIEW IF EXISTS [dbo].[a]]b'c/d];")]
    [TestCase("public.a%22b%3Fc.sql", ScriptObjectType.Views, Platform.PostgreSQL, "DROP VIEW IF EXISTS \"public\".\"a\"\"b?c\";")]
    [TestCase("a`b%5Cc.sql", ScriptObjectType.Views, Platform.MySQL, "DROP VIEW IF EXISTS `a``b\\c`;")]
    // A table trigger's file is schema.table.trigger: SQL Server drops it by schema and name, PostgreSQL on its table.
    [TestCase("dbo.Orders.trg_Audit.sql", ScriptObjectType.Triggers, Platform.SqlServer, "DROP TRIGGER IF EXISTS [dbo].[trg_Audit];")]
    [TestCase("public.orders.trg_audit.sql", ScriptObjectType.Triggers, Platform.PostgreSQL, "DROP TRIGGER IF EXISTS \"trg_audit\" ON \"public\".\"orders\";")]
    // An overloaded routine's file carries its argument types, which name the one overload to drop.
    [TestCase("public.my_func(integer, text).sql", ScriptObjectType.Functions, Platform.PostgreSQL, "DROP FUNCTION IF EXISTS \"public\".\"my_func\"(integer, text);")]
    public void GenerateDropStatement_NamesTheObjectTheFileWasWrittenFor(string file, ScriptObjectType type, Platform platform, string expected)
    {
        Assert.That(CleanupScriptGenerator.GenerateDropStatement(file, type, platform), Is.EqualTo(expected));
    }
}
