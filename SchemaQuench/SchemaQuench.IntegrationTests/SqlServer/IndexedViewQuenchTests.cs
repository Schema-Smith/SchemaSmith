// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[TestFixture]
public class IndexedViewQuenchTests
{
    // Runs on the suite's shared kindled main database, isolated by a fixture-owned schema. The product name
    // is unique too: IndexedViewQuench drops every view its product owns that the call does not declare.
    private readonly string _schema;
    private readonly string _productName;
    private string _connectionString;
    private string _mainDb = "";

    public IndexedViewQuenchTests()
    {
        var token = Guid.NewGuid().ToString("N")[..8];
        _schema = "ivq_" + token;
        _productName = "IvQuenchTests_" + token;
    }

    [OneTimeSetUp]
    public void Setup()
    {
        // Sibling engine fixtures write the same Target:* / ScriptTokens:* keys, so SqlServer's are
        // re-asserted under the shared lock before they are read.
        lock (FactoryContainer.SharedLockObject)
        {
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            FixtureSetup.ApplyTargetConfig(config);
            _mainDb = config["ScriptTokens:MainDB"]!;
            var connProps = ConnectionString.ReadProperties(config, "Target:ConnectionProperties");
            _connectionString = ConnectionString.Build(Platform.SqlServer, config["Target:Server"], _mainDb, config["Target:User"], config["Target:Password"], config["Target:Port"], connProps);
        }

        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        Schema.IntegrationTests.SqlServer.TestSchemaDrop.Drop(cmd, _schema);

        // Create the fixture schema and source table
        cmd.CommandText = $"EXEC('CREATE SCHEMA [{_schema}]')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = $@"
CREATE TABLE [{_schema}].SourceTable (Id INT NOT NULL, Name VARCHAR(100) NOT NULL, Amount DECIMAL(10,2) NOT NULL);
CREATE UNIQUE CLUSTERED INDEX UDX_SourceTable ON [{_schema}].SourceTable (Id);
";
        cmd.ExecuteNonQuery();

        conn.Close();
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        if (string.IsNullOrEmpty(_connectionString)) return;
        try
        {
            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            Schema.IntegrationTests.SqlServer.TestSchemaDrop.Drop(cmd, _schema);
            conn.Close();
        }
        catch (DbException) { /* best-effort cleanup must not mask a test result */ }
    }

    [Test]
    public void InitialQuench_CreatesViewWithClusteredAndNonclusteredIndexes()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);

        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());

        // Verify indexed view exists
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'
AND OBJECTPROPERTY(v.object_id, 'IsIndexed') = 1";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Indexed view should exist");

        // Verify clustered index exists
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Id'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Clustered index should exist");

        // Verify nonclustered index exists
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Name'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Nonclustered index should exist");

        // Verify ownership extended property
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.extended_properties ep
INNER JOIN sys.views v ON ep.major_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'
AND ep.name = 'SchemaSmith_Product' AND CAST(ep.value AS NVARCHAR(200)) = '{_productName}'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Ownership extended property should be set");

        conn.Close();
    }

    [Test]
    public void ReQuench_WithNoChanges_ViewStillExists()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());

        // Verify the view still exists
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'
AND OBJECTPROPERTY(v.object_id, 'IsIndexed') = 1";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Indexed view should still exist");

        // Verify both indexes still exist
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Id'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Clustered index should still exist");

        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Name'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Nonclustered index should still exist");

        conn.Close();
    }

    [Test]
    public void ReQuench_WithNoChanges_DoesNotRebuildView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Record object_id before re-quench
        cmd.CommandText = $@"
SELECT v.object_id FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var objectIdBefore = cmd.ExecuteScalar();

        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());

        // Verify object_id is unchanged (view was NOT dropped and recreated)
        cmd.CommandText = $@"
SELECT v.object_id FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var objectIdAfter = cmd.ExecuteScalar();
        Assert.That(objectIdAfter, Is.EqualTo(objectIdBefore), "View object_id should be unchanged (no-op re-quench)");

        conn.Close();
    }

    // B6: an indexed view's index columns were compared as written against the bracketed live list, so a hand-written
    // "Name" or "Id, Name" dropped and re-created the index on every deploy.
    [Test]
    public void ReQuench_UnbracketedIndexColumns_DoesNotRecreateTheIndex()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        var json = @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""Id""},{""Name"":""[IX_vTestSummary_Name]"",""Unique"":false,""Clustered"":false,""IndexColumns"":""Name, Id""}]}]";
        RunIndexedViewQuench(cmd, json);

        string Partitions()
        {
            cmd.CommandText = $@"SELECT STRING_AGG(CAST(p.partition_id AS VARCHAR(30)), ',') WITHIN GROUP (ORDER BY i.index_id)
  FROM sys.indexes i JOIN sys.partitions p ON p.[object_id] = i.[object_id] AND p.index_id = i.index_id
 WHERE i.[object_id] = OBJECT_ID('{_schema}.vTestSummary')";
            return cmd.ExecuteScalar()?.ToString();
        }
        var before = Partitions();
        RunIndexedViewQuench(cmd, json);
        Assert.That(Partitions(), Is.EqualTo(before), "the unchanged indexes are left as they are");

        conn.Close();
    }

    [Test]
    public void DefinitionChange_TriggersRebuild()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Record object_id before
        cmd.CommandText = $@"
SELECT v.object_id FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var objectIdBefore = cmd.ExecuteScalar();

        // Quench with a modified definition (added WHERE clause)
        RunIndexedViewQuench(cmd, ViewDefinitionWithWhereClause());

        // Verify view still exists
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'
AND OBJECTPROPERTY(v.object_id, 'IsIndexed') = 1";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Indexed view should exist after rebuild");

        // Verify object_id changed (view was dropped and recreated)
        cmd.CommandText = $@"
SELECT v.object_id FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var objectIdAfter = cmd.ExecuteScalar();
        Assert.That(objectIdAfter, Is.Not.EqualTo(objectIdBefore), "View object_id should change (definition changed triggers rebuild)");

        // Verify the definition contains the WHERE clause
        cmd.CommandText = $@"
SELECT m.definition FROM sys.sql_modules m
INNER JOIN sys.views v ON m.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var definition = cmd.ExecuteScalar()?.ToString() ?? "";
        Assert.That(definition.ToUpperInvariant(), Does.Contain("WHERE"), "Definition should contain WHERE clause");

        conn.Close();
    }

    [Test]
    public void IndexOnlyChange_DoesNotRebuildView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        // Establish the WHERE clause definition first so adding an index is an index-only change
        RunIndexedViewQuench(cmd, ViewDefinitionWithWhereClause());

        // Record object_id before
        cmd.CommandText = $@"
SELECT v.object_id FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var objectIdBefore = cmd.ExecuteScalar();

        // Quench with same definition but an additional nonclustered index
        RunIndexedViewQuench(cmd, ViewDefinitionWithThreeIndexes());

        // Verify view object_id is unchanged (view was NOT rebuilt)
        cmd.CommandText = $@"
SELECT v.object_id FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var objectIdAfter = cmd.ExecuteScalar();
        Assert.That(objectIdAfter, Is.EqualTo(objectIdBefore), "View object_id should be unchanged (index-only change)");

        // Verify the new index exists
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Amount'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "New index should exist");

        conn.Close();
    }

    [Test]
    public void EmptyArray_DropsView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Verify the view exists before
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'
AND OBJECTPROPERTY(v.object_id, 'IsIndexed') = 1";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Indexed view should exist before drop test");

        // Call with empty array
        RunIndexedViewQuench(cmd, "[]");

        // Verify the view was dropped
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(0), "Indexed view should be dropped");

        // Verify ownership extended property was removed (no view = no EP)
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.extended_properties ep
WHERE ep.name = 'SchemaSmith_Product' AND CAST(ep.value AS NVARCHAR(200)) = '{_productName}'
AND ep.major_id NOT IN (SELECT object_id FROM sys.tables)";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(0), "Ownership extended property should be removed");

        conn.Close();
    }

    [Test]
    public void IndexRemoval_RemovesIndex()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Record object_id before
        cmd.CommandText = $@"
SELECT v.object_id FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var objectIdBefore = cmd.ExecuteScalar();

        // Re-quench with only the clustered index (removing the nonclustered)
        RunIndexedViewQuench(cmd, ViewDefinitionWithClusteredOnly());

        // Verify nonclustered index no longer exists
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Name'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(0), "Nonclustered index should be removed");

        // Verify clustered index still exists
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Id'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Clustered index should still exist");

        // Verify view object_id is unchanged (index-only change)
        cmd.CommandText = $@"
SELECT v.object_id FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var objectIdAfter = cmd.ExecuteScalar();
        Assert.That(objectIdAfter, Is.EqualTo(objectIdBefore), "View object_id should be unchanged (index-only change)");

        conn.Close();
    }

    [Test]
    public void OwnershipFixup_ReassignsProduct()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Manually update the extended property to a different value
        cmd.CommandText = $@"
EXEC sp_updateextendedproperty
    @name = N'SchemaSmith_Product',
    @value = N'WrongProduct',
    @level0type = N'SCHEMA', @level0name = N'{_schema}',
    @level1type = N'VIEW', @level1name = N'vTestSummary'";
        cmd.ExecuteNonQuery();

        // Verify it was changed
        cmd.CommandText = $@"
SELECT CAST(ep.value AS NVARCHAR(200)) FROM sys.extended_properties ep
INNER JOIN sys.views v ON ep.major_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'
AND ep.name = 'SchemaSmith_Product'";
        Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("WrongProduct"), "Extended property should be set to wrong product");

        // Attempting to quench under the original product should fail — the procedure doesn't see
        // the existing view as its own and tries to CREATE it, causing a name conflict
        var ex = Assert.Throws<Microsoft.Data.SqlClient.SqlException>(() =>
            RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes()));
        Assert.That(ex!.Message, Does.Contain("already"), "Should fail when view is owned by different product");

        // Fix ownership back and verify quench succeeds
        cmd.CommandText = $@"
EXEC sp_updateextendedproperty
    @name = N'SchemaSmith_Product',
    @value = N'{_productName}',
    @level0type = N'SCHEMA', @level0name = N'{_schema}',
    @level1type = N'VIEW', @level1name = N'vTestSummary'";
        cmd.ExecuteNonQuery();

        Assert.DoesNotThrow(() => RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes()));

        // Verify ownership remains correct
        cmd.CommandText = $@"
SELECT CAST(ep.value AS NVARCHAR(200)) FROM sys.extended_properties ep
INNER JOIN sys.views v ON ep.major_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'
AND ep.name = 'SchemaSmith_Product'";
        Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo(_productName), "Extended property should remain with original product");

        conn.Close();
    }

    [Test]
    public void MultipleViews_QuenchedIndependently()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        // Create a second source table
        cmd.CommandText = $@"
IF OBJECT_ID('{_schema}.SourceTable2', 'U') IS NULL
BEGIN
    CREATE TABLE [{_schema}].SourceTable2 (Code INT NOT NULL, Label VARCHAR(100) NOT NULL, Value DECIMAL(10,2) NOT NULL);
    CREATE UNIQUE CLUSTERED INDEX UDX_SourceTable2 ON [{_schema}].SourceTable2 (Code);
END";
        cmd.ExecuteNonQuery();

        // Quench with two indexed views
        RunIndexedViewQuench(cmd, TwoViewDefinitions());

        // Verify both views exist
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'
AND OBJECTPROPERTY(v.object_id, 'IsIndexed') = 1";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "First indexed view should exist");

        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary2'
AND OBJECTPROPERTY(v.object_id, 'IsIndexed') = 1";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Second indexed view should exist");

        // Verify indexes on second view
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary2' AND i.name = 'IX_vTestSummary2_Code'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Second view clustered index should exist");

        // Drop the second view by quenching with only the first
        RunIndexedViewQuench(cmd, ViewDefinitionWithClusteredOnly());

        // Verify first view still exists
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "First view should still exist");

        // Verify second view was dropped
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary2'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(0), "Second view should be dropped");

        conn.Close();
    }

    [Test]
    public void CreatingView_EchoesVariantNameInOperationMessage()
    {
        var messages = new System.Collections.Generic.List<string>();
        using var conn = (Microsoft.Data.SqlClient.SqlConnection)DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.InfoMessage += (_, e) => { foreach (Microsoft.Data.SqlClient.SqlError err in e.Errors) messages.Add(err.Message); };
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);

        var json = @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""VariantName"":""Modern engines"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""}]}]";
        RunIndexedViewQuench(cmd, json);

        Assert.That(messages, Has.Some.Contains("(variant: Modern engines)"));

        EnsureViewDropped(cmd);
        conn.Close();
    }

    // The preview prints what the deploy would run, not just the narration around it, and changes nothing.
    [Test]
    public void WhatIf_PrintsTheStatementsTheDeployWouldRun()
    {
        var messages = new System.Collections.Generic.List<string>();
        using var conn = (Microsoft.Data.SqlClient.SqlConnection)DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.InfoMessage += (_, e) => { foreach (Microsoft.Data.SqlClient.SqlError err in e.Errors) messages.Add(err.Message); };
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        var view = $"[{_schema}].[vTestSummary]";

        EnsureViewExists(cmd);
        messages.Clear();
        RunIndexedViewQuench(cmd, ViewDefinitionWithWhereClause(), whatIf: true);
        var redefined = messages.ToList();
        messages.Clear();
        RunIndexedViewQuench(cmd, "[]", whatIf: true);
        var removed = messages.ToList();

        cmd.CommandText = $"SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('{view}') AND name IN ('IX_vTestSummary_Id', 'IX_vTestSummary_Name')";
        var indexesLeft = (int)cmd.ExecuteScalar()!;
        Assert.Multiple(() =>
        {
            Assert.That(redefined, Has.Some.EqualTo($"DROP INDEX [IX_vTestSummary_Name] ON {view}"));
            Assert.That(redefined, Has.Some.EqualTo($"DROP INDEX [IX_vTestSummary_Id] ON {view}"));
            Assert.That(redefined, Has.Some.EqualTo($"DROP VIEW {view}"));
            Assert.That(redefined, Has.Some.StartsWith($"CREATE VIEW {view} WITH SCHEMABINDING AS SELECT").And.Contains("WHERE Amount > 0"));
            Assert.That(removed, Has.Some.EqualTo($"DROP VIEW {view}"));
            Assert.That(indexesLeft, Is.EqualTo(2), "a preview changed the view");
        });
        conn.Close();
    }

    /// <summary>
    /// Ensures vTestSummary exists with the standard two-index definition.
    /// Idempotent — safe to call whether the view exists or not.
    /// </summary>
    private void EnsureViewExists(IDbCommand cmd)
    {
        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());
    }
    // PAD_INDEX on an indexed view index. SQL Server accepts it here (verified on 2022 with the correct
    // SET options -- an earlier probe reported a false rejection that was actually a QUOTED_IDENTIFIER
    // complaint). IGNORE_DUP_KEY is deliberately absent: the engine rejects it on a view index outright,
    // so there is nothing to manage.
    //
    // Without this, PadIndex would appear in the indexed-view JSON schema -- it rides the shared
    // SqlServerIndex type -- and silently do nothing, which is the same "editor offers a setting that
    // does nothing" defect the platform-scoping work exists to prevent.

    [Test]
    public void PadIndex_OnAnIndexedViewIndex_IsDeployed()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);
        RunIndexedViewQuench(cmd, ViewDefinitionWithPadIndex(true));

        cmd.CommandText = $@"
SELECT CONVERT(INT, i.is_padded) FROM sys.indexes i
INNER JOIN sys.views v ON v.object_id = i.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Id'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1),
            "declaring PadIndex on an indexed view index has to actually reach the engine -- otherwise the "
            + "schema offers a setting that does nothing");
    }

    [Test]
    public void PadIndex_OnAnIndexedViewIndex_IsIdempotent()
    {
        // The churn guard, same as for table indexes: if the existing-vs-desired comparison does not
        // carry PadIndex, the second deploy either drops and recreates the index or misses a change.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);
        RunIndexedViewQuench(cmd, ViewDefinitionWithPadIndex(true));
        RunIndexedViewQuench(cmd, ViewDefinitionWithPadIndex(true));

        cmd.CommandText = $@"
SELECT CONVERT(INT, i.is_padded) FROM sys.indexes i
INNER JOIN sys.views v ON v.object_id = i.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Id'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "still set after a re-deploy");
    }

    [Test]
    public void NotDeclaringPadIndex_OnAnIndexedViewIndex_LeavesItOff()
    {
        // The negative half: an emit that added PAD_INDEX unconditionally would pass the assertions above
        // while changing every indexed view index in every package.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);
        RunIndexedViewQuench(cmd, ViewDefinitionWithPadIndex(false));

        cmd.CommandText = $@"
SELECT CONVERT(INT, i.is_padded) FROM sys.indexes i
INNER JOIN sys.views v ON v.object_id = i.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Id'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.Zero);
    }

    [Test]
    public void ChangingPadIndex_OnAnExistingIndexedViewIndex_IsApplied()
    {
        // Idempotence and create-from-scratch both pass happily while the existing-vs-desired comparison
        // ignores PadIndex entirely -- proven by mutation: breaking that comparison left all three of the
        // other tests green. This is the one that exercises it.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);
        RunIndexedViewQuench(cmd, ViewDefinitionWithPadIndex(false));

        RunIndexedViewQuench(cmd, ViewDefinitionWithPadIndex(true));

        cmd.CommandText = $@"
SELECT CONVERT(INT, i.is_padded) FROM sys.indexes i
INNER JOIN sys.views v ON v.object_id = i.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Id'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1),
            "turning PadIndex on in the package has to reach an index that already exists, not only a "
            + "freshly created one");
    }

    // The live compression was read from partition 1 only, so on a partitioned view index a declared PAGE compared equal
    // while the other partitions stayed uncompressed.
    [Test]
    public void ACompressionDeclaredOnAPartitionedIndex_ReachesEveryPartition()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        var pf = $"pf_{_schema}";
        var ps = $"ps_{_schema}";
        EnsureViewDropped(cmd);
        try
        {
            var json = @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]"",""CompressionType"":""PAGE""}]}]";
            RunIndexedViewQuench(cmd, json);
            cmd.CommandText = $"CREATE PARTITION FUNCTION [{pf}] (INT) AS RANGE RIGHT FOR VALUES (10); " +
                              $"CREATE PARTITION SCHEME [{ps}] AS PARTITION [{pf}] ALL TO ([PRIMARY]);";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"CREATE UNIQUE CLUSTERED INDEX [IX_vTestSummary_Id] ON [{_schema}].[vTestSummary] ([Id]) " +
                              $"WITH (DROP_EXISTING = ON, DATA_COMPRESSION = PAGE ON PARTITIONS (1)) ON [{ps}]([Id])";
            cmd.ExecuteNonQuery();

            RunIndexedViewQuench(cmd, json);

            cmd.CommandText = $"SELECT COUNT(*) FROM sys.partitions WHERE [object_id] = OBJECT_ID('[{_schema}].[vTestSummary]') AND index_id = 1 AND data_compression_desc <> 'PAGE'";
            Assert.That((int)cmd.ExecuteScalar()!, Is.Zero, "every partition of the index is compressed as declared");
        }
        finally
        {
            EnsureViewDropped(cmd);
            cmd.CommandText = $"IF EXISTS (SELECT 1 FROM sys.partition_schemes WHERE [name] = '{ps}') DROP PARTITION SCHEME [{ps}]; " +
                              $"IF EXISTS (SELECT 1 FROM sys.partition_functions WHERE [name] = '{pf}') DROP PARTITION FUNCTION [{pf}];";
            cmd.ExecuteNonQuery();
        }
    }

    private static string ViewDefinitionWithPadIndex(bool padIndex) =>
        @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]"",""FillFactor"":70,""PadIndex"":"
        + (padIndex ? "true" : "false") + @"}]}]";



    /// <summary>
    /// Drops vTestSummary (and any other views) by quenching with an empty array.
    /// </summary>
    // B6: a view of the declared name that this product does not own reached CREATE VIEW and failed with the raw
    // "There is already an object named ..." (2714), which names neither the product nor what to do.
    [Test]
    public void AnUnownedViewOfTheSameName_IsRefusedByName()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        EnsureViewDropped(cmd);
        try
        {
            cmd.CommandText = $"EXEC('CREATE VIEW [{_schema}].[vTestSummary] AS SELECT 1 AS x')";
            cmd.ExecuteNonQuery();

            var ex = Assert.Throws<Microsoft.Data.SqlClient.SqlException>(() => RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes()));
            Assert.That(ex!.Number, Is.Not.EqualTo(2714), ex.Message);
            Assert.That(ex.Message, Does.Contain("vTestSummary").And.Contain("not owned"), ex.Message);
        }
        finally
        {
            cmd.CommandText = $"DROP VIEW IF EXISTS [{_schema}].[vTestSummary]";
            cmd.ExecuteNonQuery();
        }
    }

    // B6: a view this product created whose index never made it (an earlier deploy failed between the two) is not an
    // indexed view, so it was not seen as existing, and the CREATE VIEW failed on it with 2714 on every later deploy.
    [Test]
    public void AnOwnedViewLeftWithoutItsIndex_IsRebuilt()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        EnsureViewDropped(cmd);
        cmd.CommandText = $@"EXEC('CREATE VIEW [{_schema}].[vTestSummary] WITH SCHEMABINDING AS SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [{_schema}].SourceTable GROUP BY Id, Name')
EXEC sp_addextendedproperty 'SchemaSmith_Product', N'{_productName}', 'SCHEMA', N'{_schema}', 'VIEW', N'vTestSummary'";
        cmd.ExecuteNonQuery();

        Assert.DoesNotThrow(() => RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes()));
        cmd.CommandText = $"SELECT OBJECTPROPERTY(OBJECT_ID('[{_schema}].[vTestSummary]'), 'IsIndexed')";
        Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1), "the view is indexed");
    }

    // B6: creating and dropping an indexed view wrote no change-audit row, so the deploy summary never counted them.
    [Test]
    public void CreatingAndDroppingAnIndexedView_IsAudited()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        EnsureViewDropped(cmd);
        int Audit(string action)
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ObjectType = 'indexedView' AND ObjectName = '{_schema}.vTestSummary' AND ActionType = '{action}'";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
        cmd.CommandText = $"DELETE FROM SchemaSmith.ChangeAudit WHERE ObjectName = '{_schema}.vTestSummary'";
        cmd.ExecuteNonQuery();

        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());
        Assert.That(Audit("created"), Is.EqualTo(1), "the create is audited");
        EnsureViewDropped(cmd);
        Assert.That(Audit("dropped"), Is.EqualTo(1), "the drop is audited");
    }

    private void EnsureViewDropped(IDbCommand cmd)
    {
        RunIndexedViewQuench(cmd, "[]");
    }

    // #242. ReQuench_WithNoChanges_ViewStillExists asserts the view is still THERE, which a drop-and-recreate
    // satisfies just as well as leaving it alone. This asserts the view's object_id is stable across three
    // deploys: re-creating an indexed view rebuilds its clustered index, so churn here is expensive.
    [Test]
    public void ReQuench_WithNoChanges_DoesNotRecreateTheView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());
        cmd.CommandText = $@"SELECT v.object_id FROM sys.views v
                            INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
                            WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var firstId = cmd.ExecuteScalar();
        Assert.That(firstId, Is.Not.Null, "setup: the indexed view must exist after the first deploy");

        for (var pass = 2; pass <= 3; pass++)
        {
            RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());
            cmd.CommandText = $@"SELECT v.object_id FROM sys.views v
                                INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
                                WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(firstId),
                $"pass {pass}: the indexed view was dropped and re-created for an unchanged declaration");
        }

        conn.Close();
    }

    // Definitions name their schema as the placeholder IvSchema: the database is shared, so it resolves to
    // this fixture's own schema here.
    private void RunIndexedViewQuench(IDbCommand cmd, string indexedViewJson, bool whatIf = false)
    {
        indexedViewJson = indexedViewJson.Replace("[IvSchema]", $"[{_schema}]");
        cmd.CommandTimeout = 300;
        cmd.CommandText = $@"EXEC [SchemaSmith].[IndexedViewQuench]
    @ProductName = '{_productName}',
    @IndexedViewSchema = '{indexedViewJson.Replace("'", "''")}',
    @WhatIf = {(whatIf ? 1 : 0)},
    @UpdateFillFactor = 0,
    @TemplateName = N'Main',
    @SchemaName = N''";
        TransientRetry.Run(() => cmd.ExecuteNonQuery());
    }

    private static string ViewDefinitionWithTwoIndexes()
    {
        return @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""},{""Name"":""[IX_vTestSummary_Name]"",""Unique"":false,""Clustered"":false,""IndexColumns"":""[Name]""}]}]";
    }

    private static string ViewDefinitionWithWhereClause()
    {
        return @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable WHERE Amount > 0 GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""},{""Name"":""[IX_vTestSummary_Name]"",""Unique"":false,""Clustered"":false,""IndexColumns"":""[Name]""}]}]";
    }

    private static string ViewDefinitionWithThreeIndexes()
    {
        return @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable WHERE Amount > 0 GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""},{""Name"":""[IX_vTestSummary_Name]"",""Unique"":false,""Clustered"":false,""IndexColumns"":""[Name]""},{""Name"":""[IX_vTestSummary_Amount]"",""Unique"":false,""Clustered"":false,""IndexColumns"":""[Name],[Id]""}]}]";
    }

    private static string ViewDefinitionWithClusteredOnly()
    {
        return @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""}]}]";
    }

    private static string TwoViewDefinitions()
    {
        return @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""}]},{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary2]"",""Definition"":""SELECT Code, Label, COUNT_BIG(*) AS Cnt, SUM(Value) AS TotalValue FROM [IvSchema].SourceTable2 GROUP BY Code, Label"",""Indexes"":[{""Name"":""[IX_vTestSummary2_Code]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Code]""}]}]";
    }

    private static string ViewDefinitionWithUniqueNameIndex()
    {
        // Same as TwoIndexes but IX_vTestSummary_Name is now UNIQUE
        return @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""},{""Name"":""[IX_vTestSummary_Name]"",""Unique"":true,""Clustered"":false,""IndexColumns"":""[Name]""}]}]";
    }

    private static string ViewDefinitionWithDifferentClusteredColumns()
    {
        // Same view definition but clustered index now covers both Id and Name
        return @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id],[Name]""},{""Name"":""[IX_vTestSummary_Name]"",""Unique"":false,""Clustered"":false,""IndexColumns"":""[Name]""}]}]";
    }

    /// <summary>
    /// Tags an index with an extended property marker. If the index is dropped, the marker disappears.
    /// </summary>
    private void TagIndex(IDbCommand cmd, string indexName)
    {
        cmd.CommandText = $@"
IF EXISTS (SELECT 1 FROM sys.extended_properties ep
           INNER JOIN sys.indexes i ON ep.major_id = i.object_id AND ep.minor_id = i.index_id
           INNER JOIN sys.views v ON i.object_id = v.object_id
           INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
           WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = '{indexName}' AND ep.name = 'TestMarker')
    EXEC sp_dropextendedproperty 'TestMarker', 'SCHEMA', '{_schema}', 'VIEW', 'vTestSummary', 'INDEX', '{indexName}';
EXEC sp_addextendedproperty 'TestMarker', 'alive',
    'SCHEMA', '{_schema}', 'VIEW', 'vTestSummary', 'INDEX', '{indexName}'";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Checks whether the extended property marker still exists on an index.
    /// Returns true if the index was NOT dropped (marker survives).
    /// </summary>
    private bool IndexMarkerSurvived(IDbCommand cmd, string indexName)
    {
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.extended_properties ep
INNER JOIN sys.indexes i ON ep.major_id = i.object_id AND ep.minor_id = i.index_id
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = '{indexName}'
AND ep.name = 'TestMarker'";
        return (int)cmd.ExecuteScalar()! > 0;
    }

    // --- Index Diff Optimization Tests ---

    [Test]
    public void IndexDiff_UnchangedIndexesSurvive_WhenNonclusteredPropertyChanges()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        // Establish baseline with two indexes
        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());

        // Tag both indexes with markers
        TagIndex(cmd, "IX_vTestSummary_Id");
        TagIndex(cmd, "IX_vTestSummary_Name");

        // Change the nonclustered index to UNIQUE (property change)
        RunIndexedViewQuench(cmd, ViewDefinitionWithUniqueNameIndex());

        // Clustered index should survive (marker intact)
        Assert.That(IndexMarkerSurvived(cmd, "IX_vTestSummary_Id"), Is.True,
            "Clustered index should NOT be dropped when only a nonclustered index changes");

        // Nonclustered index was recreated (marker gone)
        Assert.That(IndexMarkerSurvived(cmd, "IX_vTestSummary_Name"), Is.False,
            "Changed nonclustered index should be dropped and recreated");

        // Verify the nonclustered index is now UNIQUE
        cmd.CommandText = $@"
SELECT i.is_unique FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Name'";
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(true), "Nonclustered index should now be unique");

        conn.Close();
    }

    [Test]
    public void IndexDiff_AllIndexesDropped_WhenClusteredIndexChanges()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        // Establish baseline with two indexes
        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());

        // Tag both indexes
        TagIndex(cmd, "IX_vTestSummary_Id");
        TagIndex(cmd, "IX_vTestSummary_Name");

        // Change the clustered index columns
        RunIndexedViewQuench(cmd, ViewDefinitionWithDifferentClusteredColumns());

        // Both indexes should be recreated (markers gone) because clustered changed
        Assert.That(IndexMarkerSurvived(cmd, "IX_vTestSummary_Id"), Is.False,
            "Clustered index should be dropped when its columns change");
        Assert.That(IndexMarkerSurvived(cmd, "IX_vTestSummary_Name"), Is.False,
            "Nonclustered indexes must be dropped when clustered index changes");

        // Verify both indexes exist with correct properties
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Id' AND i.type = 1";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Clustered index should be recreated");

        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Name'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Nonclustered index should be recreated");

        conn.Close();
    }

    [Test]
    public void IndexDiff_AddNewIndex_ExistingIndexesSurvive()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        // Establish baseline with two indexes
        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());

        // Tag both indexes
        TagIndex(cmd, "IX_vTestSummary_Id");
        TagIndex(cmd, "IX_vTestSummary_Name");

        // Add a third index (same definition, extra nonclustered)
        var threeIndexes = @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""},{""Name"":""[IX_vTestSummary_Name]"",""Unique"":false,""Clustered"":false,""IndexColumns"":""[Name]""},{""Name"":""[IX_vTestSummary_Cnt]"",""Unique"":false,""Clustered"":false,""IndexColumns"":""[Cnt]""}]}]";
        RunIndexedViewQuench(cmd, threeIndexes);

        // Both original indexes should survive (markers intact)
        Assert.That(IndexMarkerSurvived(cmd, "IX_vTestSummary_Id"), Is.True,
            "Clustered index should survive when adding a new nonclustered index");
        Assert.That(IndexMarkerSurvived(cmd, "IX_vTestSummary_Name"), Is.True,
            "Existing nonclustered index should survive when adding a new one");

        // New index should exist
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Cnt'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "New nonclustered index should be created");

        conn.Close();
    }

    [Test]
    public void IndexDiff_NoChanges_AllIndexesSurvive()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        // Establish baseline
        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());

        // Tag both indexes
        TagIndex(cmd, "IX_vTestSummary_Id");
        TagIndex(cmd, "IX_vTestSummary_Name");

        // Re-quench with identical definition
        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());

        // Both markers should survive — no indexes were touched
        Assert.That(IndexMarkerSurvived(cmd, "IX_vTestSummary_Id"), Is.True,
            "Clustered index should survive no-op re-quench");
        Assert.That(IndexMarkerSurvived(cmd, "IX_vTestSummary_Name"), Is.True,
            "Nonclustered index should survive no-op re-quench");

        conn.Close();
    }

    // --- ShouldApplyExpression Gating Tests ---

    [Test]
    public void ShouldApplyExpression_False_ViewNotCreated()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);

        // A real expression evaluating false on the target must gate the view out — the
        // old C# filter only treated the literal string "false" as a gate, so "1 = 0"
        // would wrongly deploy.
        var json = @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""ShouldApplyExpression"":""1 = 0"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""}]}]";
        RunIndexedViewQuench(cmd, json);

        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(0), "Indexed view gated by a false ShouldApplyExpression should NOT be created");

        conn.Close();
    }

    [Test]
    public void ShouldApplyExpression_True_ViewCreated()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);

        var json = @"[{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""ShouldApplyExpression"":""1 = 1"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""}]}]";
        RunIndexedViewQuench(cmd, json);

        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'
AND OBJECTPROPERTY(v.object_id, 'IsIndexed') = 1";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "Indexed view with a true ShouldApplyExpression should be created");

        EnsureViewDropped(cmd);
        conn.Close();
    }

    [Test]
    public void ShouldApplyExpression_SameNamedVariants_MatchingOneCreated()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);

        // Two same-named variants with mutually exclusive expressions: the matching one
        // (1 = 1, with a WHERE clause) must be created; the other (1 = 0) must be gated out.
        var json = @"[
{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""VariantName"":""Legacy"",""ShouldApplyExpression"":""1 = 0"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""}]},
{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""VariantName"":""Modern"",""ShouldApplyExpression"":""1 = 1"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable WHERE Amount > 0 GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""}]}]";
        RunIndexedViewQuench(cmd, json);

        // The view should exist and be the Modern variant (has the WHERE clause)
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'
AND OBJECTPROPERTY(v.object_id, 'IsIndexed') = 1";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "The matching variant should be created");

        cmd.CommandText = $@"
SELECT m.definition FROM sys.sql_modules m
INNER JOIN sys.views v ON m.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        var definition = cmd.ExecuteScalar()?.ToString() ?? "";
        Assert.That(definition.ToUpperInvariant(), Does.Contain("WHERE"), "The Modern variant (with WHERE clause) should be the one created");

        EnsureViewDropped(cmd);
        conn.Close();
    }

    [Test]
    public void ShouldApplyExpression_SameNamedVariants_BothSurviving_FailsWithMutuallyExclusiveError()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);

        // Two same-named variants whose ShouldApplyExpressions both evaluate true on this target.
        // SQL Server allows one view per (schema, name), so both surviving the gate is unhonorable
        // and the quench must fail with the mutual-exclusivity THROW (51000).
        var json = @"[
{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""VariantName"":""A"",""ShouldApplyExpression"":""1 = 1"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""}]},
{""Schema"":""[IvSchema]"",""Name"":""[vTestSummary]"",""VariantName"":""B"",""ShouldApplyExpression"":""1 = 1"",""Definition"":""SELECT Id, Name, COUNT_BIG(*) AS Cnt, SUM(Amount) AS TotalAmount FROM [IvSchema].SourceTable WHERE Amount > 0 GROUP BY Id, Name"",""Indexes"":[{""Name"":""[IX_vTestSummary_Id]"",""Unique"":true,""Clustered"":true,""IndexColumns"":""[Id]""}]}]";

        var ex = Assert.Throws<Microsoft.Data.SqlClient.SqlException>(() => RunIndexedViewQuench(cmd, json));
        Assert.That(ex!.Message, Does.Contain("mutually exclusive"));

        // No view should have been created.
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(0), "No view should be created when both variants survive the gate");

        EnsureViewDropped(cmd);
        conn.Close();
    }

    [Test]
    public void IndexDiff_RemoveIndex_OtherIndexesSurvive()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        // Establish baseline with two indexes
        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());

        // Tag both indexes
        TagIndex(cmd, "IX_vTestSummary_Id");
        TagIndex(cmd, "IX_vTestSummary_Name");

        // Remove nonclustered index (keep only clustered)
        RunIndexedViewQuench(cmd, ViewDefinitionWithClusteredOnly());

        // Clustered should survive
        Assert.That(IndexMarkerSurvived(cmd, "IX_vTestSummary_Id"), Is.True,
            "Clustered index should survive when a nonclustered index is removed");

        // Nonclustered should be gone
        cmd.CommandText = $@"
SELECT COUNT(*) FROM sys.indexes i
INNER JOIN sys.views v ON i.object_id = v.object_id
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name = '{_schema}' AND v.name = 'vTestSummary' AND i.name = 'IX_vTestSummary_Name'";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(0), "Removed nonclustered index should be gone");

        conn.Close();
    }

    private List<string> ViewGrants(IDbCommand cmd)
    {
        cmd.CommandText = $@"
SELECT p.state_desc COLLATE DATABASE_DEFAULT + ' ' + p.permission_name COLLATE DATABASE_DEFAULT + ISNULL(' (' + c.name COLLATE DATABASE_DEFAULT + ')', '') + ' TO ' + USER_NAME(p.grantee_principal_id) COLLATE DATABASE_DEFAULT
  FROM sys.database_permissions p
  LEFT JOIN sys.columns c ON c.object_id = p.major_id AND c.column_id = p.minor_id
 WHERE p.class = 1 AND p.major_id = OBJECT_ID('[{_schema}].[vTestSummary]') AND p.grantee_principal_id = USER_ID('iv_perm_user')
 ORDER BY 1";
        return ReadStrings(cmd);
    }

    private List<string> ViewProperties(IDbCommand cmd)
    {
        cmd.CommandText = $@"
SELECT ISNULL(c.name COLLATE DATABASE_DEFAULT + ':', '') + ep.name COLLATE DATABASE_DEFAULT + '=' + CONVERT(NVARCHAR(200), ep.value) COLLATE DATABASE_DEFAULT
  FROM sys.extended_properties ep
  LEFT JOIN sys.columns c ON c.object_id = ep.major_id AND c.column_id = ep.minor_id
 WHERE ep.class = 1 AND ep.major_id = OBJECT_ID('[{_schema}].[vTestSummary]') AND ep.name NOT IN ('SchemaSmith_Product', 'SchemaSmith_Template')
 ORDER BY 1";
        return ReadStrings(cmd);
    }

    private static List<string> ReadStrings(IDbCommand cmd)
    {
        var results = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) results.Add(reader.GetString(0));
        return results;
    }

    [Test]
    public void DefinitionChange_KeepsPermissionsAndExtendedProperties_OnTheRecreatedView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);
        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());
        cmd.CommandText = $@"
IF USER_ID('iv_perm_user') IS NULL CREATE USER iv_perm_user WITHOUT LOGIN;
GRANT SELECT ON [{_schema}].[vTestSummary] TO iv_perm_user;
DENY UPDATE ON [{_schema}].[vTestSummary] TO iv_perm_user;
GRANT SELECT ([Name]) ON [{_schema}].[vTestSummary] TO iv_perm_user WITH GRANT OPTION;
EXEC sp_addextendedproperty 'MS_Description', 'kept view', 'SCHEMA', '{_schema}', 'VIEW', 'vTestSummary';
EXEC sp_addextendedproperty 'MS_Description', 'kept column', 'SCHEMA', '{_schema}', 'VIEW', 'vTestSummary', 'COLUMN', 'Id';";
        cmd.ExecuteNonQuery();
        var grantsBefore = ViewGrants(cmd);
        var propertiesBefore = ViewProperties(cmd);
        Assert.Multiple(() =>
        {
            Assert.That(grantsBefore, Has.Count.EqualTo(3), "setup: the three permissions must be on the view before the change, or the comparison below is vacuous");
            Assert.That(propertiesBefore, Has.Count.EqualTo(2), "setup: both extended properties must be on the view before the change");
        });
        cmd.CommandText = $"SELECT OBJECT_ID('[{_schema}].[vTestSummary]')";
        var objectIdBefore = (int)cmd.ExecuteScalar()!;

        RunIndexedViewQuench(cmd, ViewDefinitionWithWhereClause());

        cmd.CommandText = $"SELECT OBJECT_ID('[{_schema}].[vTestSummary]')";
        Assert.That((int)cmd.ExecuteScalar()!, Is.Not.EqualTo(objectIdBefore), "A definition change drops and re-creates the view; without that the assertions below are vacuous.");
        Assert.Multiple(() =>
        {
            Assert.That(ViewGrants(cmd), Is.EqualTo(grantsBefore),
                "DROP VIEW takes every permission with it, so the re-created view has to get each GRANT, DENY, grant option and column permission back.");
            Assert.That(ViewProperties(cmd), Is.EqualTo(propertiesBefore),
                "Extended properties on the view and its columns are not in the package, so the re-create is the only thing that can carry them.");
            cmd.CommandText = $"SELECT COUNT(*) FROM sys.extended_properties WHERE major_id = OBJECT_ID('[{_schema}].[vTestSummary]') AND minor_id = 0 AND name = 'SchemaSmith_Product'";
            Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(1), "The quench's own ownership property is written once, by the quench, and the reapply must neither duplicate it nor fail on it.");
        });

        conn.Close();
    }

    private static string ViewDefinitionWithDescription(string description) =>
        ViewDefinitionWithTwoIndexes().Replace("\"Name\":\"[vTestSummary]\",", "\"Name\":\"[vTestSummary]\",\"Description\":\"" + description + "\",");

    private string ViewDescription(IDbCommand cmd)
    {
        cmd.CommandText = $"SELECT CONVERT(NVARCHAR(MAX), ep.value) FROM sys.extended_properties ep WHERE ep.class = 1 AND ep.minor_id = 0 AND ep.name = 'MS_Description' AND ep.major_id = OBJECT_ID('[{_schema}].[vTestSummary]')";
        return cmd.ExecuteScalar() as string;
    }

    [Test]
    public void ADeclaredDescription_IsSet_ChangedInPlace_LeftAloneWhenOmitted_AndRemovedByAnEmptyString()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        EnsureViewDropped(cmd);

        RunIndexedViewQuench(cmd, ViewDefinitionWithDescription("the summary"));
        Assert.That(ViewDescription(cmd), Is.EqualTo("the summary"), "set on create");
        cmd.CommandText = $"SELECT OBJECT_ID('[{_schema}].[vTestSummary]')";
        var objectId = (int)cmd.ExecuteScalar()!;

        RunIndexedViewQuench(cmd, ViewDefinitionWithDescription("the nightly summary"));
        Assert.That(ViewDescription(cmd), Is.EqualTo("the nightly summary"), "a change converges in place");
        cmd.CommandText = $"SELECT OBJECT_ID('[{_schema}].[vTestSummary]')";
        Assert.That((int)cmd.ExecuteScalar()!, Is.EqualTo(objectId), "a description change never re-creates the view");

        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());
        Assert.That(ViewDescription(cmd), Is.EqualTo("the nightly summary"), "omitted means the description is not managed, so the database's stays");

        RunIndexedViewQuench(cmd, ViewDefinitionWithDescription(""));
        Assert.That(ViewDescription(cmd), Is.Null, "an empty string is the request to remove it");
        EnsureViewDropped(cmd);
    }

    private static string ViewDefinitionWithIndexDescription(string description) =>
        ViewDefinitionWithTwoIndexes().Replace("\"Name\":\"[IX_vTestSummary_Name]\",", "\"Name\":\"[IX_vTestSummary_Name]\",\"Description\":\"" + description + "\",");

    private string IndexDescription(IDbCommand cmd)
    {
        cmd.CommandText = $"SELECT CONVERT(NVARCHAR(MAX), ep.value) FROM sys.extended_properties ep JOIN sys.indexes i ON i.[object_id] = ep.major_id AND i.index_id = ep.minor_id WHERE ep.class = 7 AND ep.name = 'MS_Description' AND ep.major_id = OBJECT_ID('[{_schema}].[vTestSummary]') AND i.name = 'IX_vTestSummary_Name'";
        return cmd.ExecuteScalar() as string;
    }

    // An index's Description was in the generated schema and passed --Validate, but nothing deployed or extracted it.
    [Test]
    public void AnIndexDescription_IsSet_ChangedInPlace_LeftAloneWhenOmitted_RemovedByAnEmptyString_AndExtracted()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        EnsureViewDropped(cmd);

        RunIndexedViewQuench(cmd, ViewDefinitionWithIndexDescription("by name"));
        Assert.That(IndexDescription(cmd), Is.EqualTo("by name"), "set on create");
        cmd.CommandText = $"SELECT [SchemaSmith].[GenerateIndexedViewJson]('{_schema}', 'vTestSummary')";
        Assert.That(cmd.ExecuteScalar() as string, Does.Contain("\"Description\":\"by name\""), "and extracted");

        var viewIdentity = $"SELECT CONVERT(VARCHAR(20), OBJECT_ID('[{_schema}].[vTestSummary]')) + '/' + CONVERT(VARCHAR(30), create_date, 126) FROM sys.objects WHERE object_id = OBJECT_ID('[{_schema}].[vTestSummary]')";
        cmd.CommandText = viewIdentity;
        var viewBefore = cmd.ExecuteScalar() as string;
        RunIndexedViewQuench(cmd, ViewDefinitionWithIndexDescription("by customer name"));
        Assert.That(IndexDescription(cmd), Is.EqualTo("by customer name"), "a change converges");
        cmd.CommandText = viewIdentity;
        Assert.That(cmd.ExecuteScalar() as string, Is.EqualTo(viewBefore), "in place: the view and its indexes are not rebuilt for a description");

        RunIndexedViewQuench(cmd, ViewDefinitionWithTwoIndexes());
        Assert.That(IndexDescription(cmd), Is.EqualTo("by customer name"), "omitted means the description is not managed, so the database's stays");

        RunIndexedViewQuench(cmd, ViewDefinitionWithIndexDescription(""));
        Assert.That(IndexDescription(cmd), Is.Null, "an empty string is the request to remove it");
        EnsureViewDropped(cmd);
    }

    // Case is data inside a string: a change of 'a' to 'A' was read as no change, and the old view stayed.
    // This database keeps names apart by case, so there a keyword in another case is a change too, as it cannot be told from a
    // name; AccentedNameDeployTests has the database that does not.
    [TestCase("SELECT", "'OPEN'", true)]
    [TestCase("select", "'Open'", true)]
    [TestCase(" SELECT ", "'Open'", false)]
    public void AViewWhoseTextDiffersInCase_IsRebuiltOnlyWhereThatChangesIt(string select, string literal, bool rebuilt)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        static string View(string text) => $$"""[{"Schema":"[IvSchema]","Name":"[vTestSummary]","Definition":"{{text}}","Indexes":[{"Name":"[IX_vTestSummary_Id]","Unique":true,"Clustered":true,"IndexColumns":"[Id]"}]}]""";
        object Id()
        {
            cmd.CommandText = $"SELECT OBJECT_ID('[{_schema}].[vTestSummary]')";
            return cmd.ExecuteScalar();
        }

        RunIndexedViewQuench(cmd, View("SELECT Id, Name, 'Open' AS St, COUNT_BIG(*) AS Cnt FROM [IvSchema].SourceTable GROUP BY Id, Name"));
        var before = Id();
        RunIndexedViewQuench(cmd, View($"{select} Id, Name, {literal} AS St, COUNT_BIG(*) AS Cnt FROM [IvSchema].SourceTable GROUP BY Id, Name"));
        var after = Id();
        RunIndexedViewQuench(cmd, "[]");

        Assert.That(after, rebuilt ? Is.Not.EqualTo(before) : Is.EqualTo(before));
    }
}
