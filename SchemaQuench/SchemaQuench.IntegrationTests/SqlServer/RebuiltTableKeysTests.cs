// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class RebuiltTableKeysTests : RebuiltTableKeysSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "RebuiltTableKeysProduct";
    protected override string SchemaJson => "\"Schema\": \"dbo\", ";
    protected override string RelatedSchemaJson => "\"RelatedTableSchema\": \"dbo\", ";
    protected override string Int => "int";
    protected override string CaseSensitive => """{ "Name": "code", "DataType": "varchar(20)", "Nullable": false, "Collation": "Latin1_General_CS_AS" }""";
    protected override string CaseInsensitive => """{ "Name": "code", "DataType": "varchar(20)", "Nullable": false, "Collation": "Latin1_General_CI_AS" }""";
    protected override string DropTables => string.Join("; ", new[] { Table, Parent, Accepted }.Select(t => $"IF OBJECT_ID('dbo.{t}') IS NOT NULL DROP TABLE dbo.{t}"));

    protected override string TryEach(params (string Label, string Insert)[] rows) =>
        $"IF OBJECT_ID('dbo.{Accepted}') IS NULL CREATE TABLE dbo.{Accepted} (label VARCHAR(60) COLLATE DATABASE_DEFAULT)\n" +
        string.Join("\n", rows.Select(r => $"BEGIN TRY {r.Insert}; INSERT INTO {Accepted} VALUES ('{r.Label}') END TRY BEGIN CATCH END CATCH"));

    protected override string Rules() => Scalar($"""
        SELECT (SELECT i.[name] + '(' + STUFF((SELECT ',' + COL_NAME(ic.[object_id], ic.column_id) + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END FROM sys.index_columns ic
                                                WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 1, '') + ')' + i.type_desc +
                       CAST(i.is_primary_key AS CHAR(1)) + CAST(i.is_unique_constraint AS CHAR(1)) + CAST(i.is_unique AS CHAR(1)) + CAST(i.is_disabled AS CHAR(1)) + '; '
                  FROM sys.indexes i WHERE i.[object_id] = OBJECT_ID('dbo.{Table}') AND i.index_id > 0 ORDER BY i.[name] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)') +
               (SELECT CASE WHEN c.is_system_named = 1 THEN 'unnamed' ELSE c.[name] END + c.[definition] + CAST(c.parent_column_id AS VARCHAR(10)) + CAST(c.is_not_trusted AS CHAR(1)) + CAST(c.is_disabled AS CHAR(1)) + '; '
                  FROM sys.check_constraints c WHERE c.parent_object_id = OBJECT_ID('dbo.{Table}') ORDER BY c.[definition] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)') +
               (SELECT f.[name] + '>' + OBJECT_NAME(f.referenced_object_id) + CAST(f.is_not_trusted AS CHAR(1)) + CAST(f.is_disabled AS CHAR(1)) + f.delete_referential_action_desc + '; '
                  FROM sys.foreign_keys f WHERE f.parent_object_id = OBJECT_ID('dbo.{Table}') ORDER BY f.[name] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
        """)?.ToString();

    // Rows that break them may be there, so each goes back in the state it had.
    [Test]
    public void ACheckAndAForeignKeyThatAreOff_ComeBackOff()
    {
        FirstDeploy();
        Exec($"ALTER TABLE {Table} NOCHECK CONSTRAINT ck_rbk_qty; ALTER TABLE {Table} NOCHECK CONSTRAINT fk_rbk_parent; UPDATE {Table} SET qty = -5, parent_id = 77 WHERE id = 1");
        var before = Rules();
        Declare("bigint");

        var deploy = Deploy();

        Assert.That(Rules(), Is.EqualTo(before), string.Join("\n", deploy.Log));
    }
}
