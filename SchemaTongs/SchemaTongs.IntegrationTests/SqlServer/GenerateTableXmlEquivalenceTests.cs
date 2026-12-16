// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Domain.SqlServer;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.SqlServer;

// Compare-side equivalence: GenerateTableXml (FOR XML PATH, for the pre-2016 binary floor that lacks
// FOR JSON) must extract a table into the SAME domain model as GenerateTableJSON — MINUS the Extensions
// bag, which is dropped on the legacy encoding by design. Runs on the modern container (FOR JSON works at
// any compat there, so this asserts the FOR-XML-PATH emit path is equivalent; genuine old-binary absence
// is a tier-2 concern). The XML proc is created from its resource (not yet kindled) and its output is
// converted back to JSON via ModelXmlSerializer.FromIngestXml before deserialization.
[Category("SqlServer")]
[TestFixture]
public class GenerateTableXmlEquivalenceTests
{
    private string _integrationDb = "";
    private string _connectionString;
    private string _testConnectionString;

    [OneTimeSetUp]
    public void OneTimeSetup()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var connProps = ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties");
        _connectionString = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], "master", config["SqlServer:User"], config["SqlServer:Password"], config["SqlServer:Port"], connProps);
        _integrationDb = $"GenerateTableXml_Test_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString()[..8]}";
        _testConnectionString = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], _integrationDb, config["SqlServer:User"], config["SqlServer:Password"], config["SqlServer:Port"], connProps);

        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE [{_integrationDb}] COLLATE {Schema.IntegrationTests.SqlServer.ForeignCollation.For(cmd)};";
        cmd.ExecuteNonQuery();

        // A non-default filegroup for the #filegroups JSON/XML equivalence test below -- reuses the new
        // database's own data-file directory rather than assuming one.
        cmd.CommandText = $@"
DECLARE @v_DataPath NVARCHAR(500) = (SELECT LEFT(physical_name, LEN(physical_name) - CHARINDEX('\', REVERSE(physical_name)) + 1) FROM sys.master_files WHERE database_id = DB_ID('{_integrationDb}') AND file_id = 1);
ALTER DATABASE [{_integrationDb}] ADD FILEGROUP [FG_Test];
EXEC('ALTER DATABASE [{_integrationDb}] ADD FILE (NAME = ''FG_Test_1'', FILENAME = ''' + @v_DataPath + 'FG_Test_1.ndf'') TO FILEGROUP [FG_Test]');";
        cmd.ExecuteNonQuery();

        conn.ChangeDatabase(_integrationDb);
        ForgeKindler.KindleTheForge(cmd, Platform.SqlServer);

        cmd.CommandText = @"
CREATE FULLTEXT CATALOG [FT_Catalog];
CREATE FULLTEXT STOPLIST [SL_Test];";
        cmd.ExecuteNonQuery();

        // GenerateTableXml is not kindled yet (that is the later ForgeKindler encoding-aware wiring task);
        // create it from its resource so this equivalence test can exercise it directly. Via KindleOneFile so
        // the GO-batched idempotent create form (pre-2016 CREATE OR ALTER replacement) is split correctly.
        ForgeKindler.KindleOneFile(cmd, "SchemaSmith.GenerateTableXml.sql", Platform.SqlServer);

        conn.Close();
    }

    [Test]
    public void GenerateTableXml_ExtractsSameModelAs_GenerateTableJson_MinusExtensions()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        // A rich table exercising every array container: identity, computed+persisted, default, NOT NULL/NULL
        // mix, PK clustered, a nonclustered index with a DESC key + INCLUDE + filter, an FK with a referential
        // action, a user statistic, an XML column with primary + secondary XML indexes, a genuine table-level
        // check (parent_column_id = 0), a full-text index (the single-object, no-json:Array container), and
        // (backlog E3) a pair of sparse columns plus their COLUMN_SET FOR ALL_SPARSE_COLUMNS aggregator --
        // the JSON/XML twin pairing the new IsColumnSet property must keep in lockstep.
        cmd.CommandText = @"
CREATE TABLE dbo.Parent (Id INT NOT NULL PRIMARY KEY, Code VARCHAR(20) NOT NULL);
CREATE UNIQUE INDEX UX_Parent_Code ON dbo.Parent (Code);

CREATE TABLE dbo.Rich (
    Id INT IDENTITY(1,1) NOT NULL,
    Name NVARCHAR(100) NOT NULL,
    Amount DECIMAL(10,2) NULL CONSTRAINT DF_Rich_Amount DEFAULT 0,
    ParentCode VARCHAR(20) NULL,
    Computed AS (Amount * 2) PERSISTED,
    Flag BIT NOT NULL,
    Doc XML NULL,
    SparseProp VARCHAR(20) SPARSE NULL,
    SpecialCols XML COLUMN_SET FOR ALL_SPARSE_COLUMNS,
    CONSTRAINT PK_Rich PRIMARY KEY CLUSTERED (Id),
    CONSTRAINT CK_Rich_Amount CHECK (Amount >= 0),
    CONSTRAINT CK_Rich_Table CHECK (Amount < 100000 OR Name IS NOT NULL),
    CONSTRAINT FK_Rich_Parent FOREIGN KEY (ParentCode) REFERENCES dbo.Parent (Code) ON DELETE SET NULL
);
CREATE NONCLUSTERED INDEX IX_Rich_Name ON dbo.Rich (Name DESC) INCLUDE (Amount) WHERE Flag = 1;
CREATE STATISTICS ST_Rich_Amount ON dbo.Rich (Amount);
CREATE PRIMARY XML INDEX XI_Primary_Doc ON dbo.Rich (Doc);
CREATE XML INDEX XI_Secondary_Doc_Path ON dbo.Rich (Doc) USING XML INDEX XI_Primary_Doc FOR PATH;
CREATE FULLTEXT INDEX ON dbo.Rich (Name) KEY INDEX PK_Rich ON FT_Catalog WITH CHANGE_TRACKING = AUTO, STOPLIST = SL_Test;

-- A user extended property on the table + a column, to prove Extensions is the ONLY documented divergence.
EXEC sys.sp_addextendedproperty 'MS_Description', 'A rich table', 'SCHEMA', [dbo], 'TABLE', [Rich], NULL, NULL;
";
        cmd.ExecuteNonQuery();

        var jsonModel = PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "Rich"), Platform.SqlServer);
        var xmlModel = PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "Rich")), Platform.SqlServer);

        // The JSON path carries Extensions; the XML (legacy) path drops it by design. Strip Extensions from
        // both and assert the rest of the model is identical.
        Assert.That(NormalizeMinusExtensions(xmlModel), Is.EqualTo(NormalizeMinusExtensions(jsonModel)));

        conn.Close();
    }

    // A temporal table whose period columns differ from the ValidFrom / ValidTo convention: both tiers write them, with
    // GeneratedAlways, Hidden and their precision, and no default.
    [Test]
    public void GenerateTableXml_CustomPeriodColumns_ExtractSameModelAs_GenerateTableJson()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE dbo.Booking (Id INT NOT NULL CONSTRAINT PK_Booking PRIMARY KEY, Note NVARCHAR(50) NULL);
ALTER TABLE dbo.Booking ADD SysStart DATETIME2(2) GENERATED ALWAYS AS ROW START HIDDEN NOT NULL DEFAULT '0001-01-01',
                            SysEnd DATETIME2(2) GENERATED ALWAYS AS ROW END HIDDEN NOT NULL DEFAULT '9999-12-31 23:59:59.99',
                            PERIOD FOR SYSTEM_TIME (SysStart, SysEnd);
ALTER TABLE dbo.Booking SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.Booking_Hist));
";
        cmd.ExecuteNonQuery();

        var jsonModel = PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "Booking"), Platform.SqlServer);
        var xmlModel = PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "Booking")), Platform.SqlServer);

        var periods = jsonModel.Columns.Cast<SqlServerColumn>().Where(c => c.GeneratedAlways != null)
            .Select(c => $"{c.Name}|{c.GeneratedAlways}|{c.DataType}|{c.Hidden}|{c.Default ?? "-"}").OrderBy(s => s).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(periods, Is.EqualTo(new[] { "[SysEnd]|RowEnd|DATETIME2(2)|True|-", "[SysStart]|RowStart|DATETIME2(2)|True|-" }));
            Assert.That(NormalizeMinusExtensions(xmlModel), Is.EqualTo(NormalizeMinusExtensions(jsonModel)), "the XML tier writes the same model");
        });

        cmd.CommandText = "ALTER TABLE dbo.Booking SET (SYSTEM_VERSIONING = OFF); DROP TABLE dbo.Booking; DROP TABLE dbo.Booking_Hist;";
        cmd.ExecuteNonQuery();
        conn.Close();
    }

    // An alias type's name, each part bracketed only where DDL needs it, the same from both tiers.
    [Test]
    public void GenerateTableXml_AliasTypeNames_AreBracketedOnlyWhereNeeded_AsBy_GenerateTableJson()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
IF SCHEMA_ID('xeq808') IS NULL EXEC('CREATE SCHEMA xeq808');
EXEC('CREATE TYPE xeq808.Code FROM INT NULL'); EXEC('CREATE TYPE xeq808.[My Code] FROM INT NULL');
EXEC('CREATE TYPE xeq808.[Order] FROM INT NULL'); EXEC('CREATE TYPE dbo.[xeq808 Plain] FROM INT NULL');";
        cmd.ExecuteNonQuery();
        cmd.CommandText = @"CREATE TABLE dbo.XmlEquivAlias (Id INT NOT NULL PRIMARY KEY, A xeq808.Code NULL, B xeq808.[My Code] NULL,
                                                         C xeq808.[Order] NULL, D dbo.[xeq808 Plain] NULL);";
        cmd.ExecuteNonQuery();
        try
        {
            var jsonModel = PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "XmlEquivAlias"), Platform.SqlServer);
            var xmlModel = PlatformDeserializer.DeserializeTable(
                ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "XmlEquivAlias")), Platform.SqlServer);
            static string Types(Table t) => string.Join("|", t.Columns.Where(c => c.Name != "[Id]").Select(c => c.DataType));
            Assert.Multiple(() =>
            {
                Assert.That(Types(jsonModel), Is.EqualTo("xeq808.Code|xeq808.[My Code]|xeq808.[Order]|[xeq808 Plain]"));
                Assert.That(Types(xmlModel), Is.EqualTo(Types(jsonModel)), "the XML tier writes the same names");
            });
        }
        finally
        {
            cmd.CommandText = @"DROP TABLE IF EXISTS dbo.XmlEquivAlias;
DROP TYPE IF EXISTS xeq808.Code; DROP TYPE IF EXISTS xeq808.[My Code]; DROP TYPE IF EXISTS xeq808.[Order]; DROP TYPE IF EXISTS dbo.[xeq808 Plain];
IF SCHEMA_ID('xeq808') IS NOT NULL EXEC('DROP SCHEMA xeq808');";
            cmd.ExecuteNonQuery();
            conn.Close();
        }
    }

    [Test]
    public void GenerateTableXml_TypedXmlColumn_ExtractsSameTwoPartCollectionNameAs_GenerateTableJson()
    {
        // A typed XML column carries a TWO-PART schema-collection name, and it is the only identifier in
        // either proc that is not a single name. That makes it the one place a QUOTENAME conversion can go
        // wrong in a way no single-name test would notice: wrapping the whole  schema + '].[' + name
        // concatenation in ONE QUOTENAME escapes the interior ']' and collapses the two parts into the single
        // name  schema].[name . Both fixtures above declare an UNTYPED  Doc XML NULL, so neither reaches this
        // path at all -- the rendering was unguarded on both encodings.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
CREATE XML SCHEMA COLLECTION dbo.XSC_Equiv AS
N'<xsd:schema xmlns:xsd=""http://www.w3.org/2001/XMLSchema"" targetNamespace=""urn:ss:equiv"">
    <xsd:element name=""r"" type=""xsd:string""/>
  </xsd:schema>';
";
        // Separate batches: a collection reference in CREATE TABLE is resolved when the batch COMPILES, so
        // a collection created earlier in the same batch does not exist yet.
        cmd.ExecuteNonQuery();
        cmd.CommandText = "CREATE TABLE dbo.XmlEquivTyped (Id INT NOT NULL, Doc XML(dbo.XSC_Equiv) NULL);";
        cmd.ExecuteNonQuery();

        var jsonModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            GenerateTableJson(cmd, "dbo", "XmlEquivTyped"), Platform.SqlServer);
        var xmlModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "XmlEquivTyped")), Platform.SqlServer);

        var jsonDoc = jsonModel.Columns.Single(c => c.Name == "[Doc]");
        var xmlDoc = xmlModel.Columns.Single(c => c.Name == "[Doc]");

        Assert.Multiple(() =>
        {
            // Pinned literally on BOTH sides: equality alone would hold if both encodings collapsed the name
            // the same way, and a collapsed name is a data type the engine cannot resolve on redeploy.
            Assert.That(jsonDoc.DataType, Does.Contain("[dbo].[XSC_Equiv]"),
                "the JSON proc must render the collection as a TWO-PART name");
            Assert.That(xmlDoc.DataType, Does.Contain("[dbo].[XSC_Equiv]"),
                "the XML twin must render the same two-part name -- one QUOTENAME around the whole "
                + "concatenation escapes the interior ']' and yields the single name dbo].[XSC_Equiv");
            Assert.That(NormalizeMinusExtensions(xmlModel), Is.EqualTo(NormalizeMinusExtensions(jsonModel)));
        });

        conn.Close();
    }

    [Test]
    public void GenerateTableXml_IdentifiersContainingABracket_ExtractSameModelAs_GenerateTableJson()
    {
        // The XML twin rendered its EXTRACTION identifiers as a raw '[' + catalog_name + ']' where the JSON
        // proc uses QUOTENAME. For every ordinary name those are BYTE-IDENTICAL, which is exactly why the
        // equivalence tests above passed over the divergence for as long as they existed: none of their
        // fixtures contains a ']'. A name that does contain one renders as the unparseable [a]b] on the XML
        // side and the correct [a]]b] on the JSON side, so extraction through the legacy encoding produced a
        // model naming objects that do not exist -- and a deploy from it would treat the real ones as
        // undeclared.
        //
        // The names below carry a ']' into each container the raw wraps fed: column, index name and index
        // column list, FK name plus its related schema/table/column, statistics name and columns, check
        // constraint name, and the full-text key index. Equality against the JSON proc is asserted, and so
        // are the literal escaped forms -- equality ALONE would pass if both encodings regressed the same
        // way, which is the failure this pair of procs is most prone to.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE dbo.[Par]]ent] (Id INT NOT NULL PRIMARY KEY, [Co]]de] VARCHAR(20) NOT NULL);
CREATE UNIQUE INDEX [UX_Par]]ent_Co]]de] ON dbo.[Par]]ent] ([Co]]de]);

CREATE TABLE dbo.[Ri]]ch] (
    Id INT NOT NULL,
    [Na]]me] NVARCHAR(100) NOT NULL,
    Amount DECIMAL(10,2) NULL,
    [Par]]entCode] VARCHAR(20) NULL,
    Flag BIT NOT NULL,
    CONSTRAINT [PK_Ri]]ch] PRIMARY KEY CLUSTERED (Id),
    CONSTRAINT [CK_Ri]]ch_Amount] CHECK (Amount >= 0),
    CONSTRAINT [FK_Ri]]ch_Par]]ent] FOREIGN KEY ([Par]]entCode]) REFERENCES dbo.[Par]]ent] ([Co]]de])
);
CREATE NONCLUSTERED INDEX [IX_Ri]]ch_Na]]me] ON dbo.[Ri]]ch] ([Na]]me] DESC) INCLUDE (Amount) WHERE Flag = 1;
CREATE STATISTICS [ST_Ri]]ch_Amount] ON dbo.[Ri]]ch] (Amount);
CREATE FULLTEXT INDEX ON dbo.[Ri]]ch] ([Na]]me]) KEY INDEX [PK_Ri]]ch] ON FT_Catalog WITH CHANGE_TRACKING = AUTO, STOPLIST = SL_Test;
";
        cmd.ExecuteNonQuery();

        var rawJson = GenerateTableJson(cmd, "dbo", "Ri]ch");
        var rawXml = GenerateTableXml(cmd, "dbo", "Ri]ch");

        // Emptiness is asserted BEFORE parsing, and on both encodings. Each proc resolves the table with
        // OBJECT_ID(@p_Schema + '.' + @p_Table); undelimited, that is NULL for a ']'-bearing name, the inner
        // JOIN sys.tables matches nothing, and the proc returns an empty rowset -- so a ']'-named table
        // extracted as NOTHING AT ALL on both encodings. Parsing first reported only "Root element is
        // missing", which names neither the proc nor the cause.
        Assert.That(rawJson, Is.Not.Empty,
            "GenerateTableJson returned NOTHING for a table whose name contains a ']'. It resolves the table "
            + "with OBJECT_ID on a concatenated name, which needs QUOTENAME on each part or it is NULL.");
        Assert.That(rawXml, Is.Not.Empty,
            "GenerateTableXml returned NOTHING for a table whose name contains a ']'. Same cause as the JSON "
            + "twin: OBJECT_ID over an undelimited concatenation resolves to NULL.");

        var jsonModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(rawJson, Platform.SqlServer);
        var xmlModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(rawXml), Platform.SqlServer);

        Assert.Multiple(() =>
        {
            // The JSON proc is the reference encoding, so its own rendering is pinned first: if THIS drifts
            // the equality assertion below would still hold while both sides were wrong together.
            Assert.That(jsonModel.Name, Is.EqualTo("[Ri]]ch]"),
                "the JSON proc must escape the ] in a table name -- it is the reference encoding here");
            Assert.That(jsonModel.Columns.Select(c => c.Name), Does.Contain("[Na]]me]"),
                "the JSON proc must escape the ] in a column name");

            Assert.That(xmlModel.Name, Is.EqualTo("[Ri]]ch]"),
                "the XML twin rendered a raw '[' + name + ']', producing the unparseable [Ri]ch]");
            Assert.That(xmlModel.Columns.Select(c => c.Name), Does.Contain("[Na]]me]"),
                "the XML twin must escape the ] in a column name the same way the JSON proc does");

            Assert.That(NormalizeMinusExtensions(xmlModel), Is.EqualTo(NormalizeMinusExtensions(jsonModel)),
                "every container -- index name and columns, FK name and its related table/column, statistics, "
                + "check constraint, full-text key index -- must read identically through both encodings. A "
                + "difference here is an extraction that names objects the database does not have.");
        });

        conn.Close();
    }

    [Test]
    public void GenerateTableXml_PartitionedTableWithMixedCompression_ExtractsSameModelAs_GenerateTableJson()
    {
        // Task C1-0b: sys.partitions is one row PER PARTITION; the prior scalar CompressionType
        // subquery raised Msg 512 the moment a table had more than one partition. Partition 2 is
        // rebuilt to PAGE while the rest stay NONE so the two encodings are compared on the highest-
        // risk case -- non-uniform compression producing the 'MIXED' sentinel -- not just the already-
        // covered uniform case, since a JSON/XML divergence here is an encoding-dependent bug that
        // would only surface on a legacy-compat target.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
CREATE PARTITION FUNCTION PF_XmlEquivPartitioned (INT) AS RANGE LEFT FOR VALUES (100, 200, 300);
CREATE PARTITION SCHEME PS_XmlEquivPartitioned AS PARTITION PF_XmlEquivPartitioned ALL TO ([PRIMARY]);

CREATE TABLE dbo.XmlEquivPartitioned (
    Id INT NOT NULL,
    Val VARCHAR(50) NULL,
    CONSTRAINT PK_XmlEquivPartitioned PRIMARY KEY CLUSTERED (Id) ON PS_XmlEquivPartitioned(Id)
) ON PS_XmlEquivPartitioned(Id);

ALTER TABLE dbo.XmlEquivPartitioned REBUILD PARTITION = 2 WITH (DATA_COMPRESSION = PAGE);
";
        cmd.ExecuteNonQuery();

        var jsonModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "XmlEquivPartitioned"), Platform.SqlServer);
        var xmlModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "XmlEquivPartitioned")), Platform.SqlServer);

        Assert.That(jsonModel.CompressionType, Is.EqualTo("MIXED"), "the JSON proc must flag non-uniform per-partition compression rather than emit one partition's value");
        Assert.That(xmlModel.CompressionType, Is.EqualTo("MIXED"), "the XML twin must agree with the JSON proc's compression reading");
        Assert.That(NormalizeMinusExtensions(xmlModel), Is.EqualTo(NormalizeMinusExtensions(jsonModel)));

        conn.Close();
    }

    [Test]
    public void GenerateTableXml_FileGroupPlacement_ExtractsSameModelAs_GenerateTableJson()
    {
        // #filegroups: table on a non-default filegroup, one index left on the default (PRIMARY) and one
        // explicitly placed on the same non-default filegroup -- exercising the emit-only-when-non-default
        // rule on both sides (table AND index) and both encodings at once.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE dbo.XmlEquivFileGroup (
    Id INT NOT NULL,
    Somedata VARCHAR(50) NULL,
    CONSTRAINT PK_XmlEquivFileGroup PRIMARY KEY NONCLUSTERED (Id) ON [PRIMARY]
) ON [FG_Test];
CREATE NONCLUSTERED INDEX IX_XmlEquivFileGroup_Somedata ON dbo.XmlEquivFileGroup (Somedata) ON [FG_Test];
";
        cmd.ExecuteNonQuery();

        var jsonModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "XmlEquivFileGroup"), Platform.SqlServer);
        var xmlModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "XmlEquivFileGroup")), Platform.SqlServer);

        Assert.Multiple(() =>
        {
            Assert.That(jsonModel.FileGroup, Is.EqualTo("[FG_Test]"));
            Assert.That(xmlModel.FileGroup, Is.EqualTo("[FG_Test]"), "the XML twin must agree with the JSON proc's table-level filegroup reading");
            Assert.That(NormalizeMinusExtensions(xmlModel), Is.EqualTo(NormalizeMinusExtensions(jsonModel)));
        });

        conn.Close();
    }

    [Test]
    public void GenerateTableXml_CdcFilegroup_ExtractsSameModelAs_GenerateTableJson()
    {
        // #417: the legacy XML encoding must carry CdcFilegroup exactly as the JSON proc does, or a pre-2016
        // target's extraction would silently drop the placement.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1) EXEC sys.sp_cdc_enable_db;
CREATE TABLE dbo.XmlEquivCdcFg (Id INT NOT NULL PRIMARY KEY, Val INT NULL);
EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'XmlEquivCdcFg', @role_name = NULL, @filegroup_name = N'FG_Test';
";
        cmd.ExecuteNonQuery();

        var jsonModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "XmlEquivCdcFg"), Platform.SqlServer);
        var xmlModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "XmlEquivCdcFg")), Platform.SqlServer);

        Assert.Multiple(() =>
        {
            Assert.That(jsonModel.CdcFilegroup, Is.EqualTo("[FG_Test]"));
            Assert.That(xmlModel.CdcFilegroup, Is.EqualTo("[FG_Test]"));
            Assert.That(NormalizeMinusExtensions(xmlModel), Is.EqualTo(NormalizeMinusExtensions(jsonModel)));
        });

        conn.Close();
    }

    [Test]
    public void GenerateTableXml_CdcSupportsNetChanges_ExtractsSameModelAs_GenerateTableJson()
    {
        // #426: the legacy XML encoding must carry net changes and CdcIndexName exactly as the JSON proc does.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1) EXEC sys.sp_cdc_enable_db;
CREATE TABLE dbo.XmlEquivCdcNet (Id INT NOT NULL PRIMARY KEY, Val INT NULL);
EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'XmlEquivCdcNet', @role_name = NULL, @supports_net_changes = 1;
CREATE TABLE dbo.XmlEquivCdcNetUix (Id INT NOT NULL, Val INT NULL);
CREATE UNIQUE INDEX UX_XmlEquivCdcNetUix ON dbo.XmlEquivCdcNetUix (Id);
EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'XmlEquivCdcNetUix', @role_name = NULL, @supports_net_changes = 1, @index_name = N'UX_XmlEquivCdcNetUix';
";
        cmd.ExecuteNonQuery();

        var jsonModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "XmlEquivCdcNet"), Platform.SqlServer);
        var xmlModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "XmlEquivCdcNet")), Platform.SqlServer);
        var jsonUix = (SqlServerTable)PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "XmlEquivCdcNetUix"), Platform.SqlServer);
        var xmlUix = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "XmlEquivCdcNetUix")), Platform.SqlServer);

        Assert.Multiple(() =>
        {
            Assert.That(jsonModel.CdcSupportsNetChanges, Is.True);
            Assert.That(xmlModel.CdcSupportsNetChanges, Is.True);
            Assert.That(NormalizeMinusExtensions(xmlModel), Is.EqualTo(NormalizeMinusExtensions(jsonModel)));
            Assert.That(xmlModel.CdcIndexName, Is.Null);
            Assert.That(xmlUix.CdcIndexName, Is.EqualTo("[UX_XmlEquivCdcNetUix]"));
            Assert.That(xmlUix.CdcSupportsNetChanges, Is.True);
            Assert.That(NormalizeMinusExtensions(xmlUix), Is.EqualTo(NormalizeMinusExtensions(jsonUix)));
        });

        conn.Close();
    }

    private string GenerateTableJson(IDbCommand cmd, string schema, string table)
    {
        cmd.CommandText = $"EXEC [SchemaSmith].GenerateTableJSON @p_Schema = '{schema}', @p_Table = '{table}'";
        using var reader = cmd.ExecuteReader();
        var json = new StringBuilder();
        while (reader.Read()) json.Append(reader.GetString(0)).Append("\r\n");
        return json.ToString();
    }

    // FOR XML output is split across rows once it exceeds ~2033 chars, so concatenate every row into the
    // single <Table> document.
    private string GenerateTableXml(IDbCommand cmd, string schema, string table)
    {
        cmd.CommandText = $"EXEC [SchemaSmith].GenerateTableXml @p_Schema = '{schema}', @p_Table = '{table}'";
        using var reader = cmd.ExecuteReader();
        var xml = new StringBuilder();
        while (reader.Read()) xml.Append(reader.GetValue(0)?.ToString());
        return xml.ToString();
    }

    // Serialize the model to JSON, then drop (a) the Extensions bag — dropped on the legacy encoding by
    // design — and (b) any empty-string scalar. The XML encoding round-trips an empty value as an empty
    // element, which SerializeXNode maps to null (then omitted on serialize); "" and absent are semantically
    // identical for these placeholder fields (OldName, Collation, mask/encryption sentinels), so normalizing
    // both to absent asserts the meaningful model is identical without a spurious ""-vs-null mismatch.
    private static string NormalizeMinusExtensions(Table table)
    {
        var token = JToken.Parse(JsonHelper.Serialize(table));
        Normalize(token);
        return token.ToString(Formatting.Indented);
    }

    private static void Normalize(JToken node)
    {
        switch (node)
        {
            case JObject o:
                foreach (var p in o.Properties().ToList())
                {
                    if (p.Name == "Extensions" || (p.Value is JValue { Type: JTokenType.String } v && (string)v.Value! == ""))
                        p.Remove();
                    else
                        Normalize(p.Value);
                }
                break;
            case JArray a:
                foreach (var item in a) Normalize(item);
                break;
        }
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, _integrationDb);
        conn.Close();
    }
}
