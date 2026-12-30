// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using NSubstitute;
using Schema.Delivery;
using Schema.Domain;
using Schema.Isolators;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Validation.Checks;

[TestFixture]
public class DataDeliveryContentCheckTests
{
    private const string PackagePath = @"C:\pkg";
    private static readonly string TemplateRoot = Path.Join(PackagePath, "Templates", "Main");
    private static readonly string ContentPath = Path.Join(TemplateRoot, "TableContents", "dbo.MediaType.tabledata");

    private IFile _mockFile;

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        _mockFile = Substitute.For<IFile>();
        FactoryContainer.Register(_mockFile);
    }

    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    private List<Finding> Check(string declaredEncoding, string content, string contentFile = "TableContents/dbo.MediaType.tabledata",
        string mergeType = "Insert/Update", string shouldApply = null, Platform platform = Platform.SqlServer, string columnType = null)
    {
        _mockFile.Exists(ContentPath).Returns(content != null);
        _mockFile.ReadAllText(ContentPath).Returns(content);
        var table = new Table { Name = "MediaType" };
        if (columnType != null) table.Columns.Add(new Column { Name = platform == Platform.SqlServer ? "[v]" : "v", DataType = columnType });
        table.DataDelivery.Add(new DataDelivery { ContentFile = contentFile, ContentEncoding = declaredEncoding, MergeType = mergeType, ShouldApplyExpression = shouldApply });
        var template = new Template { Name = "Main", FilePath = Path.Join(TemplateRoot, "Template.json") };
        template.Tables.Add(table);
        var ctx = new ValidationContext(new Product { Name = "Acme", Platform = platform }, new List<Template> { template }, PackagePath);
        return new DataDeliveryContentCheck().Run(ctx).ToList();
    }

    // DataTongs 2.8.0 wrote a negative TIME's fraction with a sign of its own.
    [TestCase(Platform.MySQL, null, "[{\"t\":\"-00:00:01.-50\"},{\"t\":\"-838:59:58.-999999\"}]", 2)]
    [TestCase(Platform.MariaDb, "Xml", "<rows><row><c n=\"t\">-00:00:01.-50</c></row></rows>", 1)]
    [TestCase(Platform.MySQL, null, "[{\"t\":\"-00:00:01.500000\",\"n\":\"see -00:00:01.-50 below\"}]", 0)]
    [TestCase(Platform.PostgreSQL, null, "[{\"t\":\"-00:00:01.-50\"}]", 0)]
    public void ATimeWithASignInItsFraction_IsAWarning(Platform platform, string encoding, string content, int values)
    {
        var findings = Check(encoding, content, platform: platform);

        Assert.That(findings.Select(f => (f.Code, f.Severity)), Is.EqualTo(values == 0 ? [] : new[] { ("SS-DATA-003", Severity.Warning) }));
        if (values > 0)
            Assert.That(findings[0].Message, Does.Contain("'-00:00:01.-50'").And.Contain($"{values} TIME value").And.Contain("Extract the data again").And.Contain("TableContents/dbo.MediaType.tabledata"));
    }

    private const string Json = "[{\"media_type_id\":1}]";
    private const string Xml = "<rows><row><c n=\"media_type_id\">1</c></row></rows>";

    [TestCase(null, Json)]
    [TestCase("Json", Json)]
    [TestCase("json", "  \r\n[]")]
    [TestCase("Xml", Xml)]
    [TestCase("Xml", "<rows/>")]
    public void ContentInItsDeclaredEncoding_IsClean(string declared, string content)
    {
        Assert.That(Check(declared, content), Is.Empty);
    }

    [TestCase(null, Xml, "Json", "XML")]
    [TestCase("Json", Xml, "Json", "XML")]
    [TestCase("Xml", Json, "Xml", "JSON")]
    public void ContentInTheOtherEncoding_IsAnError_ThatTheDeployWouldOtherwiseFindAfterOtherTablesDelivered(string declared, string content, string says, string holds)
    {
        var findings = Check(declared, content);
        Assert.That(findings, Has.Exactly(1).Items);
        Assert.Multiple(() =>
        {
            Assert.That(findings[0].Code, Is.EqualTo("SS-DATA-001"));
            Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
            Assert.That(findings[0].Location, Does.Contain("Table 'MediaType'"));
            Assert.That(findings[0].Message, Does.Contain($"ContentEncoding is {says}").And.Contain($"holds {holds}"));
        });
    }

    [TestCase("Json", "", "is empty")]
    [TestCase(null, "{\"media_type_id\":1}", "holds one Json object")]
    [TestCase("Json", "[{\"media_type_id\":1},]", "not valid Json")]
    [TestCase("Xml", "<table><row/></table>", "root element <table>")]
    public void ContentThatIsNotAListOfRows_IsAnError(string declared, string content, string says)
    {
        var findings = Check(declared, content);

        Assert.That(findings.Select(f => (f.Code, f.Severity)), Is.EqualTo(new[] { ("SS-DATA-004", Severity.Error) }));
        Assert.That(findings[0].Message, Does.Contain("'TableContents/dbo.MediaType.tabledata'").And.Contain(says));
    }

    [TestCase(Platform.SqlServer, "SQL_VARIANT", true)]
    [TestCase(Platform.SqlServer, "[sys].[sql_variant]", true)]
    [TestCase(Platform.SqlServer, "ROWVERSION", false)]
    [TestCase(Platform.SqlServer, "MONEY", false)]
    [TestCase(Platform.PostgreSQL, "money", true)]
    [TestCase(Platform.PostgreSQL, "pg_catalog.money", true)]
    [TestCase(Platform.PostgreSQL, "money[]", false)]
    [TestCase(Platform.PostgreSQL, "path ARRAY", false)]
    [TestCase(Platform.PostgreSQL, "point", false)]
    [TestCase(Platform.MySQL, "PATH", false)]
    [TestCase(Platform.SqlServer, "VARBINARY(MAX)", true)]
    [TestCase(Platform.SqlServer, "[sys].[image]", true)]
    [TestCase(Platform.PostgreSQL, "bytea", true)]
    [TestCase(Platform.PostgreSQL, "bytea[]", false)]
    [TestCase(Platform.MySQL, "LONGBLOB", true)]
    [TestCase(Platform.MariaDb, "vector(3)", true)]
    public void AValueThatWouldNotReachTheTable_IsAnError(Platform platform, string type, bool found)
    {
        var findings = Check(null, "[{\"v\":5}]", platform: platform, columnType: type);

        Assert.That(findings.Select(f => (f.Code, f.Severity)), Is.EqualTo(found ? new[] { ("SS-DATA-005", Severity.Error) } : []));
    }

    // The deploy reads every content file before it delivers a row, and stops the delivery at a file it cannot find or
    // a path outside the template, after the template's tables and the templates before it have deployed.
    [TestCase("TableContents/dbo.MediaType.tabledata", null, Severity.Error, TestName = "AContentFileThatDoesNotExist_IsAnError")]
    [TestCase("TableContents/dbo.MediaType.tabledata", "1 = 1", Severity.Warning, TestName = "AGatedDeliverysMissingContentFile_IsAWarning_ItFailsOnlyWhenTheGateIsTrue")]
    [TestCase("../outside.tabledata", null, Severity.Error, TestName = "AContentFileOutsideTheTemplate_IsAnError")]
    [TestCase("", null, Severity.Error, TestName = "ADeliveryWithNoContentFile_IsAnError")]
    public void AContentFileTheDeployCannotRead_IsReported(string contentFile, string shouldApply, Severity severity)
    {
        var findings = Check("Json", null, contentFile, shouldApply: shouldApply);
        Assert.That(findings, Has.Exactly(1).Items, string.Join("; ", findings.Select(f => f.Message)));
        Assert.Multiple(() =>
        {
            Assert.That(findings[0].Code, Is.EqualTo("SS-DATA-002"));
            Assert.That(findings[0].Severity, Is.EqualTo(severity));
            Assert.That(findings[0].Location, Does.Contain("Table 'MediaType'"));
            Assert.That(findings[0].Message, Does.Contain($"'{contentFile}'"));
        });
    }

    // SS-JSON-001 reports the value itself; SS-DATA-001 would otherwise say "ContentEncoding is Json" of a "Csv".
    [Test]
    public void AnUnknownContentEncoding_IsNotJudgedAsJson()
    {
        Assert.That(Check("Csv", Xml), Is.Empty);
    }

    [Test]
    public void AMissingContentFile_NamesThePathItLookedFor()
    {
        var findings = Check("Json", null);
        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Message, Does.Contain(ContentPath));
    }

    [TestCase("{{DataFolder}}/dbo.MediaType.tabledata", "Insert/Update", TestName = "AContentFileNamedByAToken_IsResolvedAtDeploy")]
    [TestCase("TableContents/dbo.MediaType.tabledata", "None", TestName = "ADeliveryWithMergeTypeNone_ReadsNoFile")]
    [TestCase("", null, TestName = "ADeliveryWithNoMergeType_ReadsNoFile")]
    public void AContentFileTheDeployNeverReads_IsNotReported(string contentFile, string mergeType)
    {
        Assert.That(Check("Json", null, contentFile, mergeType), Is.Empty);
    }
}
