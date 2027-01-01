// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// The table-level features that need no Change Data Capture on the database; those that do are in <see cref="DeployPathCdcTests"/>.
/// </summary>
[Category("SqlServer")]
[TestFixture]
public class DeployPathTableFeatureTests : DeployPathScenarioFixture
{
    // "RelatedTable": "sales.Customer" was placed whole behind the default schema ([dbo].[sales.Customer]) and the deploy
    // failed. A full deploy, not the procedure alone, because the prefix is read when the package loads.
    [Test]
    public void AForeignKeyWithASchemaQualifiedRelatedTable_ReferencesThatSchema()
    {
        const string setup = "EXEC('CREATE SCHEMA sales'); CREATE TABLE sales.Customer ([Id] INT NOT NULL CONSTRAINT [PK_Customer] PRIMARY KEY);";
        RunScenario("DeployFkSchema", null, (deploy, db, cmd) =>
        {
            deploy("""
                { "Schema": "[dbo]", "Name": "[DeployProbe]",
                  "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false },
                               { "Name": "[CustomerId]", "DataType": "INT", "Nullable": true } ],
                  "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ],
                  "ForeignKeys": [ { "Name": "[FK_DeployProbe_Customer]", "Columns": "[CustomerId]", "RelatedTable": "sales.Customer", "RelatedColumns": "[Id]" } ] }
                """);
            cmd.CommandText = "SELECT OBJECT_SCHEMA_NAME(referenced_object_id) + '.' + OBJECT_NAME(referenced_object_id) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('dbo.DeployProbe')";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("sales.Customer"));
        }, setupObjects: setup);
    }

    // The shape SchemaTongs writes to Prerequisites/, an Objects folder: that pass runs ahead of table creation, and the
    // script is create-only, so the second deploy finds the keys and changes nothing.
    [Test]
    public void AnAlwaysEncryptedTable_DeploysToAnEmptyDatabase_WithItsKeysFromAPrerequisiteScript()
    {
        RunScenario("DeployAeKeys", null, (deploy, db, cmd) =>
        {
            _prerequisiteScript = """
                IF NOT EXISTS (SELECT 1 FROM sys.column_master_keys WHERE [name] = N'CMK_Deploy')
                  EXEC(N'CREATE COLUMN MASTER KEY [CMK_Deploy] WITH (KEY_STORE_PROVIDER_NAME = N''MSSQL_CERTIFICATE_STORE'', KEY_PATH = N''CurrentUser/My/0123456789ABCDEF'')')
                IF NOT EXISTS (SELECT 1 FROM sys.column_encryption_keys WHERE [name] = N'CEK_Deploy')
                  EXEC(N'CREATE COLUMN ENCRYPTION KEY [CEK_Deploy] WITH VALUES (COLUMN_MASTER_KEY = [CMK_Deploy], ALGORITHM = ''RSA_OAEP'', ENCRYPTED_VALUE = 0x016E0000016300)')
                """;
            const string table = """
                { "Schema": "[dbo]", "Name": "[DeployProbe]",
                  "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false },
                               { "Name": "[Ssn]", "DataType": "CHAR(11)", "Nullable": true, "Collation": "Latin1_General_BIN2",
                                 "EncryptionType": "DETERMINISTIC", "EncryptionKey": "CEK_Deploy", "EncryptionAlgorithm": "AEAD_AES_256_CBC_HMAC_SHA_256" } ],
                  "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
                """;
            deploy(table);
            deploy(table);
            cmd.CommandText = "SELECT k.[name] COLLATE DATABASE_DEFAULT + ':' + c.encryption_type_desc COLLATE DATABASE_DEFAULT FROM sys.columns c " +
                              "JOIN sys.column_encryption_keys k ON k.column_encryption_key_id = c.column_encryption_key_id WHERE c.[object_id] = OBJECT_ID('dbo.DeployProbe')";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("CEK_Deploy:DETERMINISTIC"));
        });
    }

    // SecurityPolicies is an after-tables folder: a policy names its table, which the same deploy has just created.
    [Test]
    public void ASecurityPolicy_IsCreatedAfterTheTableItProtects_ByARealDeploy()
    {
        const string setup = "EXEC('CREATE SCHEMA sec'); EXEC('CREATE FUNCTION sec.fn_rep(@Rep AS SYSNAME) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @Rep = USER_NAME()');";
        RunScenario("DeployRls", null, (deploy, db, cmd) =>
        {
            _securityPolicyScript = """
                IF OBJECT_ID(N'[sec].[ProbePolicy]') IS NULL
                  EXEC(N'CREATE SECURITY POLICY [sec].[ProbePolicy] ADD FILTER PREDICATE [sec].[fn_rep]([SalesRep]) ON [dbo].[DeployProbe] WITH (STATE = ON, SCHEMABINDING = ON)')
                """;
            const string table = """
                { "Schema": "[dbo]", "Name": "[DeployProbe]",
                  "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[SalesRep]", "DataType": "SYSNAME", "Nullable": false } ],
                  "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
                """;
            deploy(table);
            deploy(table);
            cmd.CommandText = "SELECT OBJECT_NAME(target_object_id) FROM sys.security_predicates WHERE [object_id] = OBJECT_ID(N'sec.ProbePolicy')";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("DeployProbe"));
        }, setupObjects: setup);
    }

    // A schema-bound policy holds the columns its predicates pass: changing one failed the deploy (5074 / 4922). The
    // policy here is not in the package, the case where nothing else could put it back.
    [Test]
    public void ASchemaBoundSecurityPolicy_OverAChangingColumn_IsDroppedAndCreatedAgain_ByARealDeploy()
    {
        const string setup = "EXEC('CREATE SCHEMA sec'); EXEC('CREATE FUNCTION sec.fn_rep(@Rep AS NVARCHAR(200)) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @Rep = USER_NAME()');";
        RunScenario("DeployRlsChange", null, (deploy, db, cmd) =>
        {
            static string Table(string type) => $$"""
                { "Schema": "[dbo]", "Name": "[DeployProbe]",
                  "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[SalesRep]", "DataType": "{{type}}", "Nullable": false } ],
                  "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
                """;
            deploy(Table("NVARCHAR(50)"));
            cmd.CommandText = "CREATE SECURITY POLICY [sec].[HandMade] ADD FILTER PREDICATE [sec].[fn_rep]([SalesRep]) ON [dbo].[DeployProbe], " +
                              "ADD BLOCK PREDICATE [sec].[fn_rep]([SalesRep]) ON [dbo].[DeployProbe] AFTER INSERT WITH (STATE = OFF, SCHEMABINDING = ON)";
            cmd.ExecuteNonQuery();

            deploy(Table("NVARCHAR(100)"));
            cmd.CommandText = "SELECT CONVERT(VARCHAR(10), max_length) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.DeployProbe') AND [name] = 'SalesRep'";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("200"), "the column changed");
            cmd.CommandText = "SELECT CONVERT(VARCHAR(10), sp.is_enabled) + ':' + CONVERT(VARCHAR(10), sp.is_schema_bound) + ':' + " +
                              "CONVERT(VARCHAR(10), (SELECT COUNT(*) FROM sys.security_predicates p WHERE p.[object_id] = sp.[object_id])) " +
                              "FROM sys.security_policies sp WHERE sp.[object_id] = OBJECT_ID(N'sec.HandMade')";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("0:1:2"), "and the policy is back as it was: off, schema-bound, both predicates");
        }, setupObjects: setup);
    }

    // A partially contained database keeps its catalog in a fixed collation and its temp tables in its own, so every
    // comparison of the two was a collation conflict and nothing could be deployed there.
    [TestCase(false)]
    [TestCase(true)]
    public void ATable_DeploysAndRedeploys_IntoAPartiallyContainedDatabase_ByARealDeploy(bool xmlIngest)
    {
        RunScenario("DeployContained", null, (deploy, db, cmd) =>
        {
            static string Table(string labelType) => $$"""
                { "Schema": "[dbo]", "Name": "[DeployProbe]",
                  "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false },
                               { "Name": "[Qty]", "DataType": "INT", "Nullable": false, "Default": "0", "CheckExpression": "[Qty] >= 0" },
                               { "Name": "[Label]", "DataType": "{{labelType}}", "Nullable": true, "Description": "What the row is" },
                               { "Name": "[Twice]", "DataType": "INT", "Nullable": true, "ComputedExpression": "[Qty] * 2" } ],
                  "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" },
                               { "Name": "[IX_DeployProbe_Positive]", "IndexColumns": "[Qty]", "IncludeColumns": "[Label]", "FilterExpression": "[Qty] > 0" } ],
                  "Statistics": [ { "Name": "[ST_DeployProbe_Label]", "Columns": "[Label]" } ] }
                """;
            deploy(Table("NVARCHAR(40)"));
            deploy(Table("NVARCHAR(80)"));
            cmd.CommandText = "SELECT CONVERT(VARCHAR(10), max_length) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.DeployProbe') AND [name] = 'Label'";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("160"), "the redeploy changed the column");
        }, xmlIngest: xmlIngest, contained: true);
    }

    // SchemaQuench feeds the parse script to the server itself, outside the kindled procedures, so a JSON index has to
    // survive that path too: created, and left alone by a redeploy.
    [TestCase(false)]
    [TestCase(true)]
    public void AJsonIndex_IsCreatedAndLeftAloneByARealDeploy(bool xmlIngest)
    {
        RunScenario("DeployJsonIndex", null, (deploy, db, cmd) =>
        {
            cmd.CommandText = "SELECT CASE WHEN OBJECT_ID('sys.json_indexes') IS NULL THEN 0 ELSE 1 END";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) Assert.Ignore("JSON indexes need SQL Server 2025.");
            const string table = """
                { "Schema": "[dbo]", "Name": "[DeployProbe]",
                  "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Doc]", "DataType": "JSON", "Nullable": true } ],
                  "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ],
                  "JsonIndexes": [ { "Name": "[JX_DeployProbe]", "Column": "[Doc]", "Paths": [ "$.b", "$.a" ] } ] }
                """;
            const string rowset = "SELECT MAX(p.partition_id) FROM sys.internal_tables it JOIN sys.partitions p ON p.[object_id] = it.[object_id] "
                                  + "WHERE it.parent_object_id = OBJECT_ID('dbo.DeployProbe') AND it.parent_minor_id = INDEXPROPERTY(OBJECT_ID('dbo.DeployProbe'), 'JX_DeployProbe', 'IndexID')";
            deploy(table);
            cmd.CommandText = "SELECT COUNT(*) FROM sys.json_index_paths WHERE [object_id] = OBJECT_ID('dbo.DeployProbe')";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(2), "the declared JSON index reaches the database with its paths");
            cmd.CommandText = rowset;
            var before = cmd.ExecuteScalar();
            deploy(table);
            cmd.CommandText = rowset;
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(before), "and a redeploy leaves it alone");
        }, xmlIngest: xmlIngest);
    }

    [Test]
    public void ADeclaredDisabledIndex_IsDisabledByARealDeploy()
    {
        RunScenario("DeployDisabledIndex", null, (deploy, db, cmd) =>
        {
            deploy("""
                { "Schema": "[dbo]", "Name": "[DeployProbe]",
                  "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Code]", "DataType": "INT", "Nullable": true } ],
                  "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" },
                               { "Name": "[IX_DeployProbe_Code]", "IndexColumns": "[Code]", "Disabled": true } ] }
                """);
            cmd.CommandText = "SELECT is_disabled FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.DeployProbe') AND [name] = 'IX_DeployProbe_Code'";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1), "the declared Disabled state reaches the database");
        });
    }

    // A real deploy runs each table step as its own batch over temp tables the session created, not through the
    // TableQuench wrapper; a step with nothing to do says so there too.
    [Test]
    public void AStepWithNothingToDo_IsSkippedAndLogged_ByARealDeploy()
    {
        const string table = """
            { "Schema": "[dbo]", "Name": "[DeployProbe]",
              "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false },
                           { "Name": "[Code]", "DataType": "VARCHAR(20)", "Nullable": false },
                           { "Name": "[Qty]", "DataType": "INT", "Nullable": true, "Default": "((0))", "CheckExpression": "[Qty] >= 0" } ],
              "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" },
                           { "Name": "[IX_DeployProbe_Code]", "IndexColumns": "[Code]" } ] }
            """;
        RunScenario("DeploySkips", null, (deploy, db, cmd) =>
        {
            deploy(table);
            deploy(table);

            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("Skipping extended properties: none declared")));
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("Skipping constraint enforcement and validation: no foreign key or check constraint declares it")));
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("Skipping index disabled state: no index is declared disabled and none is disabled")));
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("Skipping XML index comparison: the database has no XML index")));
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("Skipping spatial index comparison: the database has no spatial index")));
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("Skipping full-text index comparison: the database has no full-text index")));
            _progressLog.DidNotReceive().Info(Arg.Is<string>(m => m.Contains("Collect Existing XML Index Definitions")));
            _progressLog.DidNotReceive().Info(Arg.Is<string>(m => m.Contains("Collect Existing Spatial Index Definitions")));
            _progressLog.DidNotReceive().Info(Arg.Is<string>(m => m.Contains("Collect Existing FullText Indexes")));
        });
    }

    // The merge reports what an append-only ledger table kept as it was; those counts are only worth anything in the log.
    [Test]
    public void AnAppendOnlyLedgerDelivery_CountsWhatItLeftAlone_InTheDeployLog()
    {
        const string table = """
            { "Schema": "[dbo]", "Name": "[DeployProbe]", "Ledger": "AppendOnly",
              "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false },
                           { "Name": "[V]", "DataType": "NVARCHAR(20)", "Nullable": true } ],
              "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ],
              "DataDelivery": { "ContentFile": "DeployProbe.tabledata", "MergeType": "Insert/Update/Delete" } }
            """;
        RunScenario("DeployLedgerData", null, (deploy, db, cmd) =>
        {
            cmd.CommandText = "SELECT CAST(PARSENAME(CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(50)), 4) AS INT)";
            if (Convert.ToInt32(cmd.ExecuteScalar()) < 16) Assert.Ignore("Ledger tables need SQL Server 2022.");
            _tableData = """[{"Id":1,"V":"a"},{"Id":9,"V":"z"}]""";
            deploy(table);
            _tableData = """[{"Id":1,"V":"b"},{"Id":2,"V":"c"}]""";
            deploy(table);

            cmd.CommandText = "SELECT STRING_AGG(CONCAT(Id, ':', V), ',') WITHIN GROUP (ORDER BY Id) FROM dbo.DeployProbe";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("1:a,2:c,9:z"), "new rows inserted, existing rows untouched");
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("1 delivered rows differ from rows already in the append-only ledger table [dbo].[DeployProbe]")));
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("1 rows of the append-only ledger table [dbo].[DeployProbe] are not in the delivered data")));
        });
    }

    // Delivery runs on a connection of its own; a deploy that delivers nothing must not hold one more connection for it.
    [Test]
    public void ADeployThatDeliversNothing_HoldsNoConnectionForDelivery()
    {
        const string plain = """
            { "Schema": "[dbo]", "Name": "[DeployProbe]",
              "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
            """;
        const string delivered = """
            { "Schema": "[dbo]", "Name": "[DeployProbe]",
              "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ],
              "DataDelivery": { "ContentFile": "DeployProbe.tabledata", "MergeType": "Insert/Update/Delete" } }
            """;
        RunScenario("DeployConnections", null, (deploy, db, cmd) =>
        {
            var gate = new object();
            int open = 0, peak = 0;
            var factory = Substitute.For<IDbConnectionFactory>();
            factory.GetDbConnection(Arg.Any<string>()).Returns(ci =>
            {
                var connection = (DbConnection)new SqlServerConnectionFactory().GetDbConnection(ci.Arg<string>());
                connection.StateChange += (_, e) =>
                {
                    lock (gate)
                    {
                        if (e.CurrentState == ConnectionState.Open) peak = Math.Max(peak, ++open);
                        else if (e.OriginalState == ConnectionState.Open) open--;
                    }
                };
                return connection;
            });
            deploy(plain);
            FactoryContainer.Register(factory);
            try
            {
                deploy(plain);
                var withoutDelivery = peak;
                peak = 0;
                _tableData = """[{"Id":1}]""";
                deploy(delivered);

                Assert.That(withoutDelivery, Is.LessThan(peak), "connections held at once, delivering nothing vs delivering a table");
            }
            finally
            {
                FactoryContainer.Unregister<IDbConnectionFactory>();
            }
        });
    }

    // A package that says nothing about Disabled still means enabled, so an index someone disabled is rebuilt: the step
    // runs for what the database holds even when the package declares nothing it acts on.
    [Test]
    public void AnIndexDisabledByHand_IsRebuiltByARealDeploy_ThoughThePackageSaysNothingAboutIt()
    {
        const string table = """
            { "Schema": "[dbo]", "Name": "[DeployProbe]",
              "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Code]", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" },
                           { "Name": "[IX_DeployProbe_Code]", "IndexColumns": "[Code]" } ] }
            """;
        RunScenario("DeployReenableIndex", null, (deploy, db, cmd) =>
        {
            deploy(table);
            cmd.CommandText = "ALTER INDEX [IX_DeployProbe_Code] ON dbo.DeployProbe DISABLE";
            cmd.ExecuteNonQuery();

            deploy(table);

            cmd.CommandText = "SELECT is_disabled FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.DeployProbe') AND [name] = 'IX_DeployProbe_Code'";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(0), "an index disabled by hand is enabled again");
        });
    }

    // An edge table needs no columns of its own, and SQL Server takes it only without a column list. Its empty column list made
    // the whole CREATE TABLE NULL, which dropped it from the batch: the deploy succeeded and the table was never created.
    [TestCase(false)]
    [TestCase(true)]
    public void AnEdgeTableWithNoColumnsOfItsOwn_IsCreatedByARealDeploy(bool xmlIngest)
    {
        using (var conn = OpenMaster())
        using (var probe = conn.CreateCommand())
        {
            probe.CommandText = "SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))";
            if (Convert.ToInt32(probe.ExecuteScalar()) < 14) Assert.Ignore("Graph tables are SQL Server 2017.");
        }
        RunScenario("DeployBareEdge", null, (deploy, db, cmd) =>
        {
            const string edge = """{ "Schema": "[dbo]", "Name": "[DeployProbe]", "GraphType": "Edge", "Columns": [] }""";
            deploy(edge);
            deploy(edge);

            cmd.CommandText = "SELECT is_edge FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.DeployProbe')";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(true), "the edge table is created, and a second deploy leaves it be");
        }, xmlIngest: xmlIngest);
    }

    // The last edge constraint leaving the package is still dropped: the package then declares none, and the step runs
    // because the table holds one.
    [Test]
    public void TheLastEdgeConstraint_LeavingThePackage_IsDroppedByARealDeploy()
    {
        using (var conn = OpenMaster())
        using (var probe = conn.CreateCommand())
        {
            probe.CommandText = "SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))";
            if (Convert.ToInt32(probe.ExecuteScalar()) < 15) Assert.Ignore("Edge constraints are SQL Server 2019.");
        }
        const string setup = "CREATE TABLE dbo.ProbePerson ([Id] INT NOT NULL) AS NODE; CREATE TABLE dbo.ProbeCity ([Id] INT NOT NULL) AS NODE;";
        RunScenario("DeployEdgeConstraintGone", null, (deploy, db, cmd) =>
        {
            deploy("""
                { "Schema": "[dbo]", "Name": "[DeployProbe]", "GraphType": "Edge",
                  "Columns": [ { "Name": "[Since]", "DataType": "DATE", "Nullable": true } ],
                  "EdgeConstraints": [ { "Name": "[EC_DeployProbe]", "Clauses": [ { "FromTable": "[dbo].[ProbePerson]", "ToTable": "[dbo].[ProbeCity]" } ] } ] }
                """);
            deploy("""
                { "Schema": "[dbo]", "Name": "[DeployProbe]", "GraphType": "Edge",
                  "Columns": [ { "Name": "[Since]", "DataType": "DATE", "Nullable": true } ] }
                """);

            cmd.CommandText = "SELECT COUNT(*) FROM sys.edge_constraints WHERE parent_object_id = OBJECT_ID('dbo.DeployProbe')";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.Zero, "the edge constraint the package no longer declares is dropped");
        }, setupObjects: setup);
    }

    [Test]
    public void AnEdgeConstraint_IsCreatedByARealDeploy()
    {
        // Edge constraints are SQL Server 2019 (major 15). Below it the edge table deploys without one, as a recorded skip.
        bool supported;
        using (var conn = OpenMaster())
        using (var probe = conn.CreateCommand())
        {
            probe.CommandText = "SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))";
            supported = Convert.ToInt32(probe.ExecuteScalar()) >= 15;
        }
        const string setup = "CREATE TABLE dbo.ProbePerson ([Id] INT NOT NULL) AS NODE; CREATE TABLE dbo.ProbeCity ([Id] INT NOT NULL) AS NODE;";
        RunScenario("DeployEdgeConstraint", null, (deploy, db, cmd) =>
        {
            deploy("""
                { "Schema": "[dbo]", "Name": "[DeployProbe]", "GraphType": "Edge",
                  "Columns": [ { "Name": "[Since]", "DataType": "DATE", "Nullable": true } ],
                  "EdgeConstraints": [ { "Name": "[EC_DeployProbe]", "Clauses": [ { "FromTable": "[dbo].[ProbePerson]", "ToTable": "[dbo].[ProbeCity]" } ], "DeleteAction": "CASCADE" } ] }
                """);
            if (!supported)
            {
                cmd.CommandText = "SELECT is_edge FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.DeployProbe')";
                Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1), "the edge table still deploys");
                _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("Edge constraint skipped: requires SQL Server 2019") && m.EndsWith(": [dbo].[DeployProbe].[EC_DeployProbe]")));
                return;
            }
            cmd.CommandText = "SELECT [name] COLLATE DATABASE_DEFAULT + ':' + delete_referential_action_desc COLLATE DATABASE_DEFAULT FROM sys.edge_constraints WHERE parent_object_id = OBJECT_ID('dbo.DeployProbe')";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("EC_DeployProbe:CASCADE"), "the declared edge constraint reaches the database");
        }, expectIncomplete: !supported, setupObjects: setup);
    }

    [Test]
    public void CdcDeclaredOnADatabaseWithoutCdc_IsRecordedAsDowngraded_ByARealDeploy()
    {
        RunScenario("DeployCdcOff", setupDatabase: null, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            Assert.That(IsTrackedByCdc(cmd), Is.False);
            // Asserted on the log, not on SchemaSmith.ChangeAudit: a real deploy reads its session's audit rows into the
            // deployment summary and then deletes them, so the table is empty afterwards whether or not the degrade ran.
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("CDC skipped: not enabled on this database") && m.EndsWith(": [dbo].[DeployProbe]")));
        }, expectIncomplete: true);
    }

    // Under 'fail' the refusal must come before anything is created. The degrade runs in the ingest batch ahead of
    // MissingTableAndColumnQuench, and a RAISERROR does not stop a batch, so a refusal the batch ignores still creates
    // the table and only then reports the failure.
    [Test]
    public void CdcDeclaredOnADatabaseWithoutCdc_UnderFail_RefusesBeforeCreatingAnything()
    {
        RunScenario("DeployCdcFail", setupDatabase: null, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            var logged = _progressLog.ReceivedCalls().Concat(_errorLog.ReceivedCalls())
                .Select(c => c.GetArguments().FirstOrDefault()?.ToString() ?? "");
            Assert.That(logged.Any(m => m.Contains("Change Data Capture requires CDC enabled on the database")), Is.True,
                "the deploy must refuse by the degrade's own message");
            cmd.CommandText = "SELECT OBJECT_ID('dbo.DeployProbe')";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(DBNull.Value), "a refused deploy must not have created the table");
        }, expectFailure: true, policy: "fail");
    }

    [TestCase("warn")]
    [TestCase("fail")]
    public void ChangeTrackingEnabledByABeforeScript_TracksTheTable_OnTheFirstDeploy(string policy)
    {
        RunScenario("DeployCtBefore", setupDatabase: null, (deploy, db, cmd) =>
        {
            _beforeScript = "IF NOT EXISTS (SELECT 1 FROM sys.change_tracking_databases WHERE database_id = DB_ID()) "
                            + "ALTER DATABASE CURRENT SET CHANGE_TRACKING = ON (CHANGE_RETENTION = 1 DAYS)";
            deploy("""
                { "Schema": "[dbo]", "Name": "[DeployProbe]", "EnableChangeTracking": true,
                  "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ],
                  "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
                """);
            cmd.CommandText = "SELECT COUNT(*) FROM sys.change_tracking_tables WHERE [object_id] = OBJECT_ID('dbo.DeployProbe')";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1),
                "the first deploy must track the table once the Before script has enabled Change Tracking");
            _progressLog.DidNotReceive().Info(Arg.Is<string>(m => m.Contains("Change Tracking skipped")));
        }, policy: policy, freshDatabase: true);
    }

    // Deferring the judgement past the Before slot must not lose it: a Before script that leaves CDC off still
    // degrades under 'warn' and still refuses under 'fail'.
    [Test]
    public void CdcStillOffAfterABeforeScript_IsRecordedAsDowngraded()
    {
        RunScenario("DeployCdcBeforeOff", setupDatabase: null, (deploy, db, cmd) =>
        {
            _beforeScript = "SELECT 1";
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            Assert.That(IsTrackedByCdc(cmd), Is.False);
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("CDC skipped: not enabled on this database") && m.EndsWith(": [dbo].[DeployProbe]")));
        }, expectIncomplete: true);
    }

    [Test]
    public void CdcStillOffAfterABeforeScript_UnderFail_IsRefused()
    {
        RunScenario("DeployCdcBeforeFail", setupDatabase: null, (deploy, db, cmd) =>
        {
            _beforeScript = "SELECT 1";
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            var logged = _progressLog.ReceivedCalls().Concat(_errorLog.ReceivedCalls())
                .Select(c => c.GetArguments().FirstOrDefault()?.ToString() ?? "");
            Assert.That(logged.Any(m => m.Contains("Change Data Capture requires CDC enabled on the database")), Is.True,
                "the deploy must refuse by the degrade's own message");
        }, expectFailure: true, policy: "fail");
    }

    // A deploy that dies part-way leaves its session's ChangeAudit rows behind, and SQL Server recycles session ids, so
    // the next deploy to get that id read them as its own and put them in its summary. Seeding every likely id makes
    // the reuse certain.
    [Test]
    public void ChangeAuditRowsLeftByAnotherSession_AreNotReportedAsThisDeploysChanges()
    {
        RunScenario("DeployStaleAudit", setupDatabase: null, (deploy, db, cmd) =>
        {
            cmd.CommandText = "INSERT SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) "
                              + "SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 'table', 'dbo.PhantomFromAnotherSession', 'created' "
                              + "FROM sys.all_columns a CROSS JOIN sys.all_columns b";
            cmd.ExecuteNonQuery();

            deploy(CdcTable(enableCdc: null, extraColumn: false));

            var summary = JObject.Parse(File.ReadAllText(Path.Join(ConfigHelper.ResolveLogPath(), "SchemaQuench - Summary.json")));
            var reported = ((JArray)summary.SelectToken("objectChanges.details") ?? [])
                .Select(d => (string)d["objectName"]).ToList();
            Assert.That(reported, Has.Some.Contains("DeployProbe"), "precondition: the summary carries this deploy's own changes");
            Assert.That(reported, Has.None.Contains("PhantomFromAnotherSession"),
                "rows another session left behind must not be reported as this deploy's changes");
        });
    }

    [Test]
    public void AChangeTrackingTable_IsTracked_ByARealDeploy()
    {
        RunScenario("DeployCt", setupDatabase: "ALTER DATABASE CURRENT SET CHANGE_TRACKING = ON (CHANGE_RETENTION = 1 DAYS)", (deploy, db, cmd) =>
        {
            deploy("""
                { "Schema": "[dbo]", "Name": "[DeployProbe]", "EnableChangeTracking": true, "TrackColumnsUpdated": true,
                  "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[A]", "DataType": "INT", "Nullable": true } ],
                  "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
                """);
            cmd.CommandText = "SELECT is_track_columns_updated_on FROM sys.change_tracking_tables WHERE [object_id] = OBJECT_ID('dbo.DeployProbe')";
            var result = cmd.ExecuteScalar();
            Assert.That(result, Is.Not.Null.And.Not.EqualTo(DBNull.Value), "an EnableChangeTracking table must be tracked after a real deploy");
            Assert.That(Convert.ToBoolean(result), Is.True, "TrackColumnsUpdated must be applied");
        });
    }

    // Tracking that the package switches off or resets takes what its readers have not read yet.
    [TestCase(""" "EnableChangeTracking": false, """, "Switching change tracking off on [dbo].[DeployProbe], as the package declares: its tracking information goes, and a reader of the changes has to read the whole table again")]
    [TestCase(""" "EnableChangeTracking": true, "TrackColumnsUpdated": true, """, "Resetting change tracking on [dbo].[DeployProbe] to set TRACK_COLUMNS_UPDATED to ON: SQL Server cannot change the option in place, so the tracking baseline goes, and every reader of the changes has to read the whole table again (CHANGE_TRACKING_MIN_VALID_VERSION gives the new baseline)")]
    [TestCase("", null)]
    public void TrackingThatGoes_IsWarnedOf_InThePreviewAndInTheDeploy(string second, string warning)
    {
        RunScenario("DeployCt", setupDatabase: "ALTER DATABASE CURRENT SET CHANGE_TRACKING = ON (CHANGE_RETENTION = 1 DAYS)", (deploy, _, cmd) =>
        {
            var expected = warning == null ? Array.Empty<string>() : new[] { warning };
            deploy(Tracked(""" "EnableChangeTracking": true, """));
            cmd.CommandText = "INSERT dbo.DeployProbe (Id) VALUES (1)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "SELECT COUNT(*) FROM sys.change_tracking_tables t CROSS APPLY CHANGETABLE(CHANGES dbo.DeployProbe, 0) c WHERE t.[object_id] = OBJECT_ID('dbo.DeployProbe')";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(1), "precondition: a change waits to be read");

            _progressLog.ClearReceivedCalls();
            Preview(() => deploy(Tracked(second)));
            Assert.That(TrackingWarnings(), Is.EqualTo(expected), "the preview");
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(1), "a preview changes nothing");

            _progressLog.ClearReceivedCalls();
            deploy(Tracked(second));
            Assert.That(TrackingWarnings(), Is.EqualTo(expected), "the deploy");
        });
    }

    [Test]
    public void ATrackedTableThatCannotBeRebuilt_IsRefusedWithTheWayThrough()
    {
        RunScenario("DeployCt", setupDatabase: "ALTER DATABASE CURRENT SET CHANGE_TRACKING = ON (CHANGE_RETENTION = 1 DAYS)", (deploy, _, cmd) =>
        {
            const string tracking = """ "EnableChangeTracking": true, """;
            deploy(Tracked(tracking));
            cmd.CommandText = "INSERT dbo.DeployProbe (Id) VALUES (1)";
            cmd.ExecuteNonQuery();

            Assert.Catch(() => deploy(Tracked(tracking + """ "RebuildPolicy": { "Mode": "ALWAYS" }, """).Replace("\"INT\"", "\"BIGINT\"")));

            var logged = string.Join("\n", _progressLog.ReceivedCalls().Concat(_errorLog.ReceivedCalls()).SelectMany(c => c.GetArguments()).OfType<string>());
            Assert.That(logged, Does.Contain("Change Tracking is enabled").And.Contain("the changes it has recorded")
                .And.Contain("Switch it off in a Before script").And.Contain("EnableChangeTracking"));
        });
    }

    private static string Tracked(string setting) => $$"""
        { "Schema": "[dbo]", "Name": "[DeployProbe]", {{setting}}
          "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ],
          "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
        """;

    // A system-versioned table whose primary-key column changes: SQL Server will not drop the key while versioning is
    // on (13557), so the deploy failed with "Could not drop constraint". Versioning is now suspended around the rebuild
    // and resumed with the SAME history table -- a custom-named one, so a resume by the default name would show -- and
    // the history rows written before the change must still be there, under the new collation.
    [Test]
    public void ATemporalTablesPrimaryKeyColumnChange_KeepsVersioningAndItsHistory()
    {
        RunScenario("DeployTemporalPk", setupDatabase: null, (deploy, db, cmd) =>
        {
            deploy(TemporalTable("Latin1_General_CS_AS"));
            cmd.CommandText = "INSERT dbo.DeployProbe (Code, Val) VALUES ('a', 1); UPDATE dbo.DeployProbe SET Val = 2;";
            cmd.ExecuteNonQuery();

            deploy(TemporalTable("Latin1_General_CI_AS"));

            cmd.CommandText = "SELECT h.[name] FROM sys.tables t JOIN sys.tables h ON h.[object_id] = t.history_table_id WHERE t.[object_id] = OBJECT_ID('dbo.DeployProbe') AND t.temporal_type = 2";
            Assert.That(cmd.ExecuteScalar() as string, Is.EqualTo("DeployProbe_Archive"), "versioning must be back on, with the same history table");
            cmd.CommandText = "SELECT COUNT(*) FROM dbo.DeployProbe_Archive WHERE Val = 1";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1), "the history written before the change must survive");
            cmd.CommandText = "SELECT STRING_AGG(OBJECT_NAME([object_id]) + ':' + collation_name, ',') WITHIN GROUP (ORDER BY OBJECT_NAME([object_id])) "
                              + "FROM sys.columns WHERE [name] = 'Code' AND [object_id] IN (OBJECT_ID('dbo.DeployProbe'), OBJECT_ID('dbo.DeployProbe_Archive'))";
            Assert.That(cmd.ExecuteScalar() as string, Is.EqualTo("DeployProbe:Latin1_General_CI_AS,DeployProbe_Archive:Latin1_General_CI_AS"));
            cmd.CommandText = "SELECT COUNT(*) FROM sys.extended_properties WHERE major_id = OBJECT_ID('dbo.DeployProbe') AND [name] = 'SchemaSmith_SuspendedHistory'";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(0), "the suspension marker must be removed once versioning is back on");
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("Mirror column changes onto the history tables of suspended temporal tables")));
            _progressLog.DidNotReceive().Info(Arg.Is<string>(m => m.Contains("Skipping history tables")));
        });
    }

    private static string TemporalTable(string collation) => $$"""
        { "Schema": "[dbo]", "Name": "[DeployProbe]", "IsTemporal": true, "HistoryTableName": "[DeployProbe_Archive]",
          "Columns": [ { "Name": "[Code]", "DataType": "VARCHAR(20)", "Nullable": false, "Collation": "{{collation}}" },
                       { "Name": "[Val]", "DataType": "INT", "Nullable": true } ],
          "Indexes": [ { "Name": "[PK_DeployProbe]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Code]" } ] }
        """;
}
