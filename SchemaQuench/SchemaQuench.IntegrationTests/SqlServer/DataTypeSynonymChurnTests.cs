// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// Data-type synonyms must not churn (parity with PostgreSQL).
///
/// <para>SQL Server accepts synonyms and <c>sys.types</c> reports the base type whatever the package
/// declared, so a column authored <c>INTEGER</c> comes back <c>int</c> and the comparison read that as
/// a type change on EVERY quench — an unnecessary column rewrite on every deploy, forever. Only
/// <c>ROWVERSION</c> was mapped before, and inline in three separate places.</para>
///
/// <para><b>Asserted at the outcome</b> — declare with the synonym, deploy twice, and
/// require the column not to be rewritten. The mapping table itself was measured against SQL Server
/// 2022 rather than assumed, so re-asserting it here would only check my arithmetic against itself.</para>
/// </summary>
[Category("SqlServer")]
[TestFixture]
[Parallelizable(scope: ParallelScope.Self)]
public class DataTypeSynonymChurnTests : BaseTableQuenchTests
{
    // One table holds a column of each type the cases below name, and is deployed twice for all of them: the deploys are
    // what these tests cost. Each case reads what the second one did to its own column. When that table does not deploy,
    // each case deploys its type alone, so the failure still names the type.
    private (IReadOnlyDictionary<string, (string Reported, int Changes)> Seen, string Failure)? _together;

    private (IReadOnlyDictionary<string, (string Reported, int Changes)> Seen, string Failure) Together => _together ??= DeployTogether();

    private (IReadOnlyDictionary<string, (string Reported, int Changes)> Seen, string Failure) DeployTogether()
    {
        try
        {
            return (DeployTwice([.. DeclaredIn(nameof(ColumnDeclaredWithASynonym_IsNotRewrittenOnRedeploy)), .. DeclaredIn(nameof(TypedXmlColumn_IsNotRewrittenOnRedeploy)),
                .. Aliases.Select(a => a.Declared)]), null);
        }
        catch (DbException e)
        {
            return (new Dictionary<string, (string Reported, int Changes)>(), e.Message);
        }
    }

    private static IEnumerable<string> DeclaredIn(string test) =>
        typeof(DataTypeSynonymChurnTests).GetMethod(test)!.GetCustomAttributes<TestCaseAttribute>().Select(c => (string)c.Arguments[0]);

    private static readonly string FixtureId = Guid.NewGuid().ToString("N")[..8];

    // What each alias case names its type, what declares it, and the type it is made from.
    private static readonly (string Name, string Declared, string From)[] Aliases =
    [
        Alias("Short", "varchar(10)", suffix: "Char"), Alias("Code(eu)", "varchar(10)", bracketed: true), Alias("My Code", "varchar(10)", bracketed: true),
        Alias("Varchar", "varchar(50)"), Alias("Char_", "char(1)"), Alias("Decimal", "decimal(10, 2)"), Alias("Binary", "binary(16)"),
        // The synonym inside a type's name, and one a name starts with.
        Alias("RowVersionKey", "int"), Alias("Characters", "varchar(10)")
    ];

    private static (string Name, string Declared, string From) Alias(string prefix, string from, string suffix = "", bool bracketed = false)
    {
        var name = $"{prefix}0{FixtureId}{suffix}";
        return (name, bracketed ? $"[dbo].[{name}]" : name, from);
    }

    private const string XmlCollection = "CREATE XML SCHEMA COLLECTION dbo.{0} AS N''<xsd:schema xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">"
                                         + "<xsd:element name=\"r\" type=\"xsd:string\"/></xsd:schema>''";

    private static void CreateXmlCollection(IDbCommand cmd, string name)
    {
        cmd.CommandText = $"IF NOT EXISTS (SELECT 1 FROM sys.xml_schema_collections WHERE [name] = '{name}') EXEC('{string.Format(XmlCollection, name)}')";
        cmd.ExecuteNonQuery();
    }

    [OneTimeSetUp]
    public void CreateTheTypesTheCasesName() => OnTheMainDatabase(cmd =>
    {
        CreateXmlCollection(cmd, "ChurnXsc");
        foreach (var alias in Aliases)
        {
            cmd.CommandText = $"CREATE TYPE [dbo].[{alias.Name}] FROM {alias.From}";
            cmd.ExecuteNonQuery();
        }
    });

    [OneTimeTearDown]
    public void DropTheAliasTypes() => OnTheMainDatabase(cmd =>
    {
        foreach (var alias in Aliases)
        {
            cmd.CommandText = $"DROP TYPE IF EXISTS [dbo].[{alias.Name}]";
            cmd.ExecuteNonQuery();
        }
    });

    private void OnTheMainDatabase(Action<IDbCommand> action)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        action(cmd);
    }

    private Dictionary<string, (string Reported, int Changes)> DeployTwice(IReadOnlyList<string> types)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"SynTable_{uid}";
        var defs = TableWithColumnTypes(table, types);
        Dictionary<string, (string, int)> seen = null;
        OnTheMainDatabase(cmd =>
        {
            try
            {
                RunTableQuenchProc(cmd, defs, productName: $"SynProduct_{uid}");

                // The churn is invisible in the column's type -- the type is right either way. Watch the
                // audit: a second deploy of an unchanged declaration must record no column change at all.
                ClearChangeAudit(cmd);
                RunTableQuenchProc(cmd, defs, productName: $"SynProduct_{uid}");
                seen = types.Select((type, i) => (type, column: ColumnOf(i)))
                    .ToDictionary(c => c.type, c => (DeployedTypeName(cmd, table, c.column), ColumnChangesRecorded(cmd, table, c.column)));
            }
            finally
            {
                DropTable(cmd, table);
            }
        });
        return seen;
    }

    private string AssertLeftAloneOnRedeploy(string declared)
    {
        if (!Together.Seen.TryGetValue(declared, out var seen)) seen = DeployTwice([declared])[declared];

        Assert.That(seen.Reported, Is.Not.Empty, "Setup: the column must deploy.");
        Assert.That(seen.Changes, Is.EqualTo(0),
            $"a column declared {declared} was altered on a redeploy of an unchanged declaration -- sys.types reports it as {seen.Reported}");
        return seen.Reported;
    }

    [Test]
    public void EveryTypeInOneTable_Deploys() => Assert.That(Together.Failure, Is.Null, "each case deployed its type alone instead");

    // Left is what a user writes; the comment is what sys.types reports back.
    [TestCase("INTEGER", TestName = "Synonym_INTEGER_DoesNotChurn")]                        // -> int
    [TestCase("DEC(10,2)", TestName = "Synonym_DEC_DoesNotChurn")]                          // -> decimal
    [TestCase("CHARACTER VARYING(50)", TestName = "Synonym_CHARACTER_VARYING_DoesNotChurn")]// -> varchar
    [TestCase("NATIONAL CHARACTER(10)", TestName = "Synonym_NATIONAL_CHARACTER_DoesNotChurn")] // -> nchar
    [TestCase("BINARY VARYING(20)", TestName = "Synonym_BINARY_VARYING_DoesNotChurn")]      // -> varbinary
    [TestCase("DOUBLE PRECISION", TestName = "Synonym_DOUBLE_PRECISION_DoesNotChurn")]      // -> float
    // Kept as a guard on the fold: ROWVERSION was the ONE mapping SQL Server already had, spread over
    // three inline REPLACE calls. Folding them into the function must not lose it.
    [TestCase("ROWVERSION", TestName = "Synonym_ROWVERSION_StillDoesNotChurn")]             // -> timestamp
    [TestCase("CHAR VARYING(5)", TestName = "Synonym_CHAR_VARYING_DoesNotChurn")]          // -> varchar(5)
    [TestCase("NATIONAL CHAR(5)", TestName = "Synonym_NATIONAL_CHAR_DoesNotChurn")]        // -> nchar(5)
    [TestCase("NATIONAL CHAR VARYING(5)", TestName = "Synonym_NATIONAL_CHAR_VARYING_DoesNotChurn")] // -> nvarchar(5)
    [TestCase("NCHAR VARYING(5)", TestName = "Synonym_NCHAR_VARYING_DoesNotChurn")]        // -> nvarchar(5)
    [TestCase("NATIONAL TEXT", TestName = "Synonym_NATIONAL_TEXT_DoesNotChurn")]           // -> ntext
    // A length, precision or scale left to its default is reported spelled out.
    [TestCase("CHAR", TestName = "Default_CHAR_DoesNotChurn")]                             // -> char(1)
    [TestCase("VARCHAR", TestName = "Default_VARCHAR_DoesNotChurn")]                       // -> varchar(1)
    [TestCase("NCHAR", TestName = "Default_NCHAR_DoesNotChurn")]                           // -> nchar(1)
    [TestCase("NVARCHAR", TestName = "Default_NVARCHAR_DoesNotChurn")]                     // -> nvarchar(1)
    [TestCase("BINARY", TestName = "Default_BINARY_DoesNotChurn")]                         // -> binary(1)
    [TestCase("VARBINARY", TestName = "Default_VARBINARY_DoesNotChurn")]                   // -> varbinary(1)
    [TestCase("CHARACTER VARYING", TestName = "Default_CHARACTER_VARYING_DoesNotChurn")]   // -> varchar(1)
    [TestCase("DECIMAL", TestName = "Default_DECIMAL_DoesNotChurn")]                       // -> decimal(18,0)
    [TestCase("DECIMAL(10)", TestName = "Default_DECIMAL_Scale_DoesNotChurn")]             // -> decimal(10,0)
    [TestCase("NUMERIC", TestName = "Default_NUMERIC_DoesNotChurn")]                       // -> numeric(18,0)
    [TestCase("NUMERIC ( 12 )", TestName = "Default_NUMERIC_Scale_DoesNotChurn")]          // -> numeric(12,0)
    [TestCase("DEC(9)", TestName = "Default_DEC_Scale_DoesNotChurn")]                      // -> decimal(9,0)
    [TestCase("FLOAT(24)", TestName = "Float24_DoesNotChurn")]                             // -> real
    [TestCase("FLOAT(1)", TestName = "Float1_DoesNotChurn")]                               // -> real
    [TestCase("FLOAT(53)", TestName = "Float53_DoesNotChurn")]                             // -> float
    [TestCase("FLOAT(25)", TestName = "Float25_DoesNotChurn")]                             // -> float
    public void ColumnDeclaredWithASynonym_IsNotRewrittenOnRedeploy(string synonym) => AssertLeftAloneOnRedeploy(synonym);

    // Typed XML: the catalog reports DOCUMENT through is_xml_document and never reports CONTENT, the default. Read
    // without it, a DOCUMENT column compared unequal to its own declaration and was altered on every deploy, and a
    // declaration spelling CONTENT out did the same.
    [TestCase("XML(DOCUMENT [dbo].[ChurnXsc])", TestName = "TypedXml_DOCUMENT_DoesNotChurn")]
    [TestCase("XML(CONTENT [dbo].[ChurnXsc])", TestName = "TypedXml_CONTENT_DoesNotChurn")]
    // Written by hand, the collection is often unbracketed; the catalog side brackets it, so it was altered on every deploy.
    [TestCase("XML(dbo.ChurnXsc)", TestName = "TypedXml_Unbracketed_DoesNotChurn")]
    [TestCase("XML(DOCUMENT dbo.ChurnXsc)", TestName = "TypedXml_DOCUMENT_Unbracketed_DoesNotChurn")]
    [TestCase("xml( content dbo.[ChurnXsc] )", TestName = "TypedXml_CONTENT_Spaced_DoesNotChurn")]
    [TestCase("XML(ChurnXsc)", TestName = "TypedXml_NoSchema_DoesNotChurn")]
    public void TypedXmlColumn_IsNotRewrittenOnRedeploy(string dataType) => AssertLeftAloneOnRedeploy(dataType);

    // The other direction: a declaration naming another collection must still move the column. A trailing space once cut
    // the last letter off the name (dbo.ChurnXscX read as dbo.ChurnXsc), and a schema that does not exist fell back to dbo.
    [Test]
    public void TypedXmlColumn_DeclaredWithAnotherCollection_IsMoved()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"XmlMove_{uid}";
        var table = $"XmlMove_{uid}";

        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        CreateXmlCollection(cmd, "ChurnXscX");

        try
        {
            RunTableQuenchProc(cmd, TableWithColumnType(table, "XML([dbo].[ChurnXsc])"), productName: product);

            RunTableQuenchProc(cmd, TableWithColumnType(table, "XML(dbo.ChurnXscX) "), productName: product);
            Assert.That(XmlCollectionOf(cmd, table), Is.EqualTo("dbo.ChurnXscX"),
                "a column declared XML(dbo.ChurnXscX) with a trailing space was left on dbo.ChurnXsc");

            Assert.That(() => RunTableQuenchProc(cmd, TableWithColumnType(table, $"XML(NoSchema{uid}.ChurnXscX)"), productName: product),
                Throws.Exception, "a collection in a schema that does not exist was read as dbo's and the column left as it was");
        }
        finally
        {
            DropTable(cmd, table);
        }
        conn.Close();
    }

    private static string XmlCollectionOf(IDbCommand cmd, string table)
    {
        cmd.CommandText = $@"
SELECT ISNULL((SELECT SCHEMA_NAME(xc.schema_id) + '.' + xc.name FROM sys.columns c
                 JOIN sys.xml_schema_collections xc ON xc.xml_collection_id = c.xml_collection_id
                WHERE c.object_id = OBJECT_ID('[dbo].[{table}]') AND c.name = 'Val'), '')";
        return cmd.ExecuteScalar() as string ?? "";
    }

    // An alias type whose name ends in CHAR was rendered with its base type's width (SHORTCHAR(10)), so it never
    // compared equal to its declaration -- and extracted that way, it could not be deployed at all.
    [Test]
    public void ColumnDeclaredWithAnAliasType_IsNotRewrittenOnRedeploy() => AssertAnAliasIsLeftAlone("Short");

    private void AssertAnAliasIsLeftAlone(string prefix)
    {
        var alias = Aliases.Single(a => a.Name.StartsWith($"{prefix}0", StringComparison.Ordinal));
        Assert.That(AssertLeftAloneOnRedeploy(alias.Declared), Is.EqualTo(alias.Name), "the column must be created with the alias type");
    }

    // A bracketed name may hold a parenthesis or a space; the type's name ends at the first one after its last bracket.
    // Cut at the first one in the text, the type was not found, so it was upper-cased (on a case-sensitive database, a
    // type that does not exist) and compared as changed on every deploy.
    [TestCase("Code(eu)", TestName = "AliasTypeNameWithAParenthesis_DeploysAndDoesNotChurn")]
    [TestCase("My Code", TestName = "AliasTypeNameWithASpace_DeploysAndDoesNotChurn")]
    public void ColumnDeclaredWithAnAliasTypeWhoseBracketedNameHoldsAParenthesisOrSpace_IsNotRewrittenOnRedeploy(string prefix) => AssertAnAliasIsLeftAlone(prefix);

    // An alias type whose name starts with a system type's (Varchar50, Char_YN) was read as that system type with
    // the rest of its name as trailing text, giving VARCHAR(1) 50: invalid DDL on every deploy.
    [TestCase("Varchar")]
    [TestCase("Char_")]
    [TestCase("Decimal")]
    [TestCase("Binary")]
    public void ColumnDeclaredWithAnAliasNamedLikeASystemType_DeploysAndIsNotRewritten(string prefix) => AssertAnAliasIsLeftAlone(prefix);

    // #582: sysname is SQL Server's own alias for nvarchar(128) -- same storage -- but sys.types names it separately, so a
    // column built one way and declared the other was altered, and every index over it dropped and rebuilt. Legacy DDL
    // that used sysname, adopted into a package that says NVARCHAR(128), took that rebuild on its first deploy.
    [TestCase("SYSNAME", "NVARCHAR(128)", TestName = "Sysname_Live_DeclaredNvarchar128_IsNotAltered")]
    [TestCase("NVARCHAR(128)", "SYSNAME", TestName = "Nvarchar128_Live_DeclaredSysname_IsNotAltered")]
    [TestCase("NVARCHAR(128)", "sysname", TestName = "Nvarchar128_Live_DeclaredLowercaseSysname_IsNotAltered")]
    public void SysnameAndNvarchar128_CompareEqual_SoTheColumnAndItsIndexAreLeftAlone(string liveType, string declaredType)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"SysnameTable_{uid}";

        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = $"CREATE TABLE [dbo].[{table}] ([Id] INT NOT NULL, [Val] {liveType} NOT NULL); "
                          + $"CREATE INDEX [IX_{table}_Val] ON [dbo].[{table}] ([Val]);";
        cmd.ExecuteNonQuery();

        try
        {
            ClearChangeAudit(cmd);
            RunTableQuenchProc(cmd, IndexedTable(table, declaredType, nullable: false), productName: $"SysnameProduct_{uid}");

            Assert.That(ColumnChangesRecorded(cmd, table), Is.EqualTo(0),
                $"a {liveType} column declared {declaredType} was altered -- the two are the same type");
            Assert.That(IndexChangesRecorded(cmd, table), Is.EqualTo(0),
                $"the index over a {liveType} column declared {declaredType} was dropped and rebuilt");
            Assert.That(DeployedTypeName(cmd, table, "Val"), Is.EqualTo(liveType.StartsWith("SYS") ? "sysname" : "nvarchar"),
                "the column was re-typed: nothing should have touched it");
        }
        finally
        {
            DropTable(cmd, table);
        }
        conn.Close();
    }

    // The equality is the type's alone. sysname only defaults to NOT NULL, so a sysname NULL column declared NOT NULL is
    // still a real change, and must still be made.
    [Test]
    public void SysnameNull_DeclaredNvarchar128NotNull_IsStillAltered()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"SysnameNullTable_{uid}";

        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = $"CREATE TABLE [dbo].[{table}] ([Id] INT NOT NULL, [Val] SYSNAME NULL);";
        cmd.ExecuteNonQuery();

        try
        {
            RunTableQuenchProc(cmd, IndexedTable(table, "NVARCHAR(128)", nullable: false), productName: $"SysnameNullProduct_{uid}");

            cmd.CommandText = $"SELECT is_nullable FROM sys.columns WHERE object_id = OBJECT_ID('[dbo].[{table}]') AND name = 'Val'";
            Assert.That(Convert.ToBoolean(cmd.ExecuteScalar()), Is.False,
                "a nullable sysname column declared NOT NULL was left nullable -- the type compares equal, the nullability does not");
        }
        finally
        {
            DropTable(cmd, table);
        }
        conn.Close();
    }

    // The sysname fold read any system alias as TYPE_NAME(system_type_id), and the CLR types (hierarchyid, geometry,
    // geography) are aliases of system type 240, which has no name: their type read as NULL, so a change to one compared
    // as unknown, was skipped, and the deploy reported success. SQL Server converts none of them in place, so the change
    // now reaches the engine and fails, naming the type.
    [TestCase("HIERARCHYID", "VARBINARY(892)")]
    [TestCase("GEOMETRY", "GEOGRAPHY")]
    public void AClrTypedColumn_DeclaredAsAnotherType_IsNotSilentlySkipped(string liveType, string declaredType)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"ClrTypeChange_{uid}";

        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = $"CREATE TABLE [dbo].[{table}] ([Id] INT NOT NULL, [Val] {liveType} NULL);";
        cmd.ExecuteNonQuery();

        try
        {
            Assert.That(() => RunTableQuenchProc(cmd, $$"""
                [ { "Schema": "[dbo]", "Name": "[{{table}}]",
                    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Val]", "DataType": "{{declaredType}}", "Nullable": true } ] } ]
                """, productName: $"ClrTypeChange_{uid}"),
                Throws.Exception.With.Message.Contains(liveType.ToLowerInvariant()),
                $"a {liveType} column declared {declaredType} was compared as unchanged");
        }
        finally
        {
            DropTable(cmd, table);
        }
        conn.Close();
    }

    private static string IndexedTable(string table, string dataType, bool nullable) => $$"""
[
  {
    "Schema": "[dbo]",
    "Name": "[{{table}}]",
    "Columns": [
      { "Name": "[Id]",  "DataType": "INT", "Nullable": false },
      { "Name": "[Val]", "DataType": "{{dataType}}", "Nullable": {{(nullable ? "true" : "false")}} }
    ],
    "Indexes": [ { "Name": "[IX_{{table}}_Val]", "IndexColumns": "[Val]" } ]
  }
]
""";

    private int IndexChangesRecorded(IDbCommand cmd, string table)
    {
        cmd.CommandText = $@"
SELECT COUNT(*) FROM SchemaSmith.ChangeAudit
 WHERE SessionId = @@SPID AND ObjectType = 'index' AND ObjectName LIKE '%{table}%'";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static string ColumnOf(int index) => index == 0 ? "Val" : $"Val{index}";

    private static string TableWithColumnType(string table, string dataType) => TableWithColumnTypes(table, [dataType]);

    private static string TableWithColumnTypes(string table, IEnumerable<string> dataTypes) => $$"""
[
  {
    "Schema": "[dbo]",
    "Name": "[{{table}}]",
    "Columns": [
      { "Name": "[Id]",  "DataType": "INT", "Nullable": false },
      {{string.Join(",\n      ", dataTypes.Select((type, i) => $$"""{ "Name": "[{{ColumnOf(i)}}]", "DataType": "{{type}}", "Nullable": true }"""))}}
    ]
  }
]
""";

    private void DropTable(IDbCommand cmd, string table)
    {
        cmd.CommandText = $"IF OBJECT_ID('[dbo].[{table}]') IS NOT NULL DROP TABLE [dbo].[{table}];";
        cmd.ExecuteNonQuery();
    }

    private string DeployedTypeName(IDbCommand cmd, string table, string column)
    {
        cmd.CommandText = $@"
SELECT ISNULL((SELECT t.name FROM sys.columns c
                 JOIN sys.types t ON t.user_type_id = c.user_type_id
                WHERE c.object_id = OBJECT_ID('[dbo].[{table}]') AND c.name = '{column}'), '')";
        return cmd.ExecuteScalar() as string ?? "";
    }

    private void ClearChangeAudit(IDbCommand cmd)
    {
        cmd.CommandText = "DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID";
        cmd.ExecuteNonQuery();
    }

    private int ColumnChangesRecorded(IDbCommand cmd, string table, string column = "Val")
    {
        cmd.CommandText = $@"
SELECT COUNT(*) FROM SchemaSmith.ChangeAudit
 WHERE SessionId = @@SPID AND ObjectType = 'column' AND REPLACE(REPLACE(ObjectName, '[', ''), ']', '') = 'dbo.{table}.{column}'";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
}
