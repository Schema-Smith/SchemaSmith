// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.Isolators;
using Schema.Utility;
using Schema.IntegrationTests.SqlServer;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// The deploy-path scenarios that turn Change Data Capture on. Enabling it writes server-wide job metadata in msdb and can
/// deadlock with another test process's DROP DATABASE, so the fixture runs after the engine's other processes.
/// </summary>
[Category("SqlServer")]
[Category("ServerGlobal")]
[TestFixture]
[NonParallelizable]
public class DeployPathCdcTests : DeployPathScenarioFixture
{
    // The one scenario that takes the whole path a user's first CDC deploy takes: a new database whose jobs do not exist
    // yet. Every other scenario finds them made.
    [Test]
    public void ACdcTable_IsEnabledRotatedAndDisabled_ByARealDeploy()
    {
        RunScenario("DeployCdc", setupDatabase: "EXEC sys.sp_cdc_enable_db", (deploy, db, cmd) =>
        {
            Assert.That(CdcTestDatabase.Jobs(cmd), Is.Empty, "precondition: the deploy itself has to make the database's CDC jobs");

            // 1. A new table: CDC is enabled after every column exists, computed column included (#420, #423).
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            Assert.That(IsTrackedByCdc(cmd), Is.True, "a new EnableCDC table must be tracked after a real deploy");
            Assert.That(NewestInstanceColumns(cmd), Is.EqualTo(new[] { "A", "Id", "Twice" }),
                "the capture instance must cover every declared column, computed ones included");
            Assert.That(CdcChanges(), Is.EqualTo(new[] { "created" }), "the summary must record CDC being enabled");
            Assert.That(CdcTestDatabase.Jobs(cmd), Is.EqualTo(new[] { "capture", "cleanup" }),
                "the first tracked table must leave the database with the jobs that capture its changes and clean them up");

            // 2. A column change rotates to an instance that includes the new column.
            deploy(CdcTable(enableCdc: true, extraColumn: true));
            Assert.That(NewestInstanceColumns(cmd), Is.EqualTo(new[] { "A", "B", "Id", "Twice" }),
                "a column change must rotate to a capture instance that includes the new column");
            Assert.That(InstanceCount(cmd), Is.EqualTo(2), "rotation keeps the old instance for the operator to drain");
            Assert.That(CdcChanges(), Is.EqualTo(new[] { "modified" }), "the summary must record the rotation");

            // 3. Leaving EnableCDC out leaves the table's CDC as it is: no disable, no rotation. It used to be disabled,
            //    losing the change table and its history, which nothing could rebuild.
            _progressLog.ClearReceivedCalls();
            deploy(CdcTable(enableCdc: null, extraColumn: true));
            Assert.That(TrackingWarnings(), Is.Empty, "nothing goes, so nothing is warned of");
            Assert.That(IsTrackedByCdc(cmd), Is.True, "an unset EnableCDC must leave the table's CDC alone");
            Assert.That(InstanceCount(cmd), Is.EqualTo(2), "an unset EnableCDC must not rotate the capture instance");

            // 4. Only an explicit false turns it off.
            const string goes = "Switching change data capture off on [dbo].[DeployProbe], as the package declares: its change tables go, with every captured row in them";
            _progressLog.ClearReceivedCalls();
            Preview(() => deploy(CdcTable(enableCdc: false, extraColumn: true)));
            Assert.That(TrackingWarnings(), Is.EqualTo(new[] { goes }), "the preview warns of what would go");
            Assert.That(IsTrackedByCdc(cmd), Is.True, "a preview changes nothing");
            _progressLog.ClearReceivedCalls();
            deploy(CdcTable(enableCdc: false, extraColumn: true));
            Assert.That(TrackingWarnings(), Is.EqualTo(new[] { goes }), "one warning for the table, though it has two capture instances");
            Assert.That(IsTrackedByCdc(cmd), Is.False, "EnableCDC false must disable CDC on the table");
            // One row for the table, though the rotation left two capture instances: the summary counts tables.
            Assert.That(CdcChanges(), Is.EqualTo(new[] { "dropped" }), "the summary must record CDC being disabled, once");
        }, freshDatabase: true);
    }

    // The CDC change rows the last deploy's summary recorded for the probe table.
    private static List<string> CdcChanges()
    {
        var summary = JObject.Parse(File.ReadAllText(Path.Join(ConfigHelper.ResolveLogPath(), "SchemaQuench - Summary.json")));
        return ((JArray)summary.SelectToken("objectChanges.details") ?? [])
            .Where(d => (string)d["objectType"] == "changeDataCapture" && ((string)d["objectName"]).Contains("DeployProbe"))
            .Select(d => (string)d["action"]).ToList();
    }

    // #426. SQL Server defaults @supports_net_changes to ON once the table has a primary key, and since the #420 move a
    // new table's key exists when CDC is enabled -- so leaving it to the engine flipped every new table to ON. Unset keeps
    // the pre-2.7 result, OFF; declaring it rotates, because an instance cannot change it in place.
    [Test]
    public void NetChanges_AreOffWhenUnset_AndADeclarationRotatesToThem()
    {
        RunScenario("DeployNet", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            Assert.That(NewestInstanceNetChanges(cmd), Is.False, "an unset CdcSupportsNetChanges must not get SQL Server's ON default");

            deploy(CdcTable(enableCdc: true, extraColumn: false, netChanges: true));
            Assert.That(InstanceCount(cmd), Is.EqualTo(2), "a declared value the instance lacks rotates to a new instance");
            Assert.That(NewestInstanceNetChanges(cmd), Is.True, "and the new instance has it");
        });
    }

    [Test]
    public void ARotation_KeepsTheInstancesNetChanges_WhenUnset()
    {
        RunScenario("DeployNetKeep", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            // OFF on a table WITH a primary key -- the one case where "keep" and SQL Server's own default (ON once a key
            // exists) disagree. Starting from ON would pass whether or not the rotation carried the value.
            deploy(CdcTable(enableCdc: true, extraColumn: false, netChanges: false));
            Assert.That(NewestInstanceNetChanges(cmd), Is.False);

            // The declaration goes away and a column is added: the column rotates, and unset keeps what the table had.
            deploy(CdcTable(enableCdc: true, extraColumn: true));
            Assert.That(InstanceCount(cmd), Is.EqualTo(2));
            Assert.That(NewestInstanceNetChanges(cmd), Is.False, "a rotation must keep net changes it was not told to change, as it keeps its filegroup");
        });
    }

    [Test]
    public void ATemplateDefault_SetsNetChanges_ForATableThatDeclaresNone()
    {
        RunScenario("DeployNetTpl", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            Assert.That(NewestInstanceNetChanges(cmd), Is.True, "the template's CdcSupportsNetChanges applies to a table that declares none");
        }, templateExtra: ", \"CdcSupportsNetChanges\": true");
    }

    [Test]
    public void NetChangesWithoutAPrimaryKey_IsRefusedByName()
    {
        RunScenario("DeployNetNoPk", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false, netChanges: true, primaryKey: false));
            // Refused by our own message, before sp_cdc_enable_table could fail on it mid-run. A failure is logged to the
            // error log, so the text is looked for across both logs rather than assuming which one carries it.
            var logged = _progressLog.ReceivedCalls().Concat(_errorLog.ReceivedCalls())
                .Select(c => c.GetArguments().FirstOrDefault()?.ToString() ?? "");
            Assert.That(logged.Any(m => m.Contains("sets CdcSupportsNetChanges true") && m.Contains("declares no primary key")), Is.True,
                "the deploy must refuse by name, not fail inside sp_cdc_enable_table");
        }, expectFailure: true);
    }

    // #432: a Before script is where a package turns CDC on for a new or restored database, and the degrade used to
    // judge the database before that slot ran -- so the first deploy recorded the tables as downgraded and tracked none.
    [TestCase("warn")]
    [TestCase("fail")]
    public void CdcEnabledByABeforeScript_TracksTheTable_OnTheFirstDeploy(string policy)
    {
        RunScenario("DeployCdcBefore", setupDatabase: null, (deploy, db, cmd) =>
        {
            _beforeScript = "IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1) EXEC sys.sp_cdc_enable_db";
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            Assert.That(IsTrackedByCdc(cmd), Is.True, "the first deploy must track the table once the Before script has enabled CDC");
            _progressLog.DidNotReceive().Info(Arg.Is<string>(m => m.Contains("CDC skipped")));
        }, policy: policy, freshDatabase: true);
    }

    // A column added by a run that then fails before the table-features step must still reach the capture instance
    // on the next run. The column work is done by then, so nothing in the next run's column diff says to rotate.
    [Test]
    public void AColumnChange_StillRotates_WhenTheRunThatMadeItFailedBeforeCdc()
    {
        RunScenario("DeployCdcResume", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));

            _betweenScript = "RAISERROR('between-scripts failure', 16, 1)";
            _nextDeployFails = true;
            deploy(CdcTable(enableCdc: true, extraColumn: true));
            _betweenScript = null;

            deploy(CdcTable(enableCdc: true, extraColumn: true));
            Assert.That(NewestInstanceColumns(cmd), Is.EqualTo(new[] { "A", "B", "Id", "Twice" }),
                "the column the failed run added must be captured once a later run completes");
        });
    }

    // The same, through --ResumeQuench. A resume skips the completed ModifiedTables step, which is where a column change
    // used to be turned into a rotation, and starts a new session, so nothing it decided survives.
    [Test]
    public void AColumnChange_StillRotates_WhenTheFailedRunIsResumed()
    {
        var checkpointDir = Path.Join(Path.GetTempPath(), $"DeployCdcResumeCkpt_{Guid.NewGuid():N}");
        RunScenario("DeployCdcResumeCk", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));

            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            var savedDir = config["CheckpointDirectory"];
            config["CheckpointDirectory"] = checkpointDir;
            try
            {
                _environment.CommandLine.Returns("--SkipKindlingForge");
                _betweenScript = "RAISERROR('between-scripts failure', 16, 1)";
                _nextDeployFails = true;
                deploy(CdcTable(enableCdc: true, extraColumn: true));
                _betweenScript = null;
                Assert.That(Directory.Exists(checkpointDir) && Directory.EnumerateFileSystemEntries(checkpointDir).Any(), Is.True,
                    "precondition: the failed run left a checkpoint to resume from");

                _environment.CommandLine.Returns("--SkipKindlingForge --ResumeQuench");
                deploy(CdcTable(enableCdc: true, extraColumn: true));
            }
            finally
            {
                config["CheckpointDirectory"] = savedDir;
                // Program.Main registers a checkpoint manager for that folder and nothing unregisters it, so the next test
                // in this process would write checkpoints into the folder deleted below.
                FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
                _environment.CommandLine.Returns("");
                try { if (Directory.Exists(checkpointDir)) Directory.Delete(checkpointDir, true); }
                catch (IOException) { /* a held handle must not fail the test */ }
            }
            Assert.That(NewestInstanceColumns(cmd), Is.EqualTo(new[] { "A", "B", "Id", "Twice" }),
                "the column the failed run added must be captured once the resumed run completes");
        });
    }

    // #427. At the two-instance limit a new column is refused before it is added: refused any later, the column already
    // exists, and once the operator follows the message and frees a slot, nothing in the next run's column diff says to
    // rotate. The recovery the message describes must end with the column captured.
    [Test]
    public void ANewColumnAtTheInstanceLimit_IsRefusedBeforeItIsAdded_AndTheRecoveryCapturesIt()
    {
        RunScenario("DeployCdcCeil", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            deploy(CdcTable(enableCdc: true, extraColumn: true));
            Assert.That(InstanceCount(cmd), Is.EqualTo(2), "precondition: both capture-instance slots are in use");

            _nextDeployFails = true;
            deploy(CdcTable(enableCdc: true, extraColumn: true, extraColumnC: true));
            var logged = _progressLog.ReceivedCalls().Concat(_errorLog.ReceivedCalls())
                .Select(c => c.GetArguments().FirstOrDefault()?.ToString() ?? "");
            Assert.That(logged.Any(m => m.Contains("CDC capture-instance limit reached")), Is.True, "refused by the limit's own message");
            cmd.CommandText = "SELECT COL_LENGTH('dbo.DeployProbe', 'C')";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(DBNull.Value), "a refused deploy must not have added the column");

            ExecuteWithDeadlockRetry(cmd, "EXEC sys.sp_cdc_disable_table @source_schema = N'dbo', @source_name = N'DeployProbe', @capture_instance = N'dbo_DeployProbe'");
            deploy(CdcTable(enableCdc: true, extraColumn: true, extraColumnC: true));
            Assert.That(NewestInstanceColumns(cmd), Is.EqualTo(new[] { "A", "B", "C", "Id", "Twice" }),
                "once a slot is free the next deploy must add the column and capture it");
        });
    }

    // #426, unset. Earlier versions enabled CDC before a new table's primary key existed, so SQL Server's default gave
    // a new table net changes OFF and a keyed existing table ON. Unset keeps both.
    [Test]
    public void NetChanges_WhenUnset_FollowSqlServersDefault_ForAnExistingKeyedTable()
    {
        RunScenario("DeployNetExisting", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: false, extraColumn: false));
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            Assert.That(NewestInstanceNetChanges(cmd), Is.True, "enabling CDC on an existing keyed table keeps what earlier versions did: ON");
        });
    }

    // Net changes can identify rows by a unique index instead of a primary key. SchemaSmith cannot declare that index,
    // so a rotation that keeps net changes has to keep the index too, or sp_cdc_enable_table fails mid-run.
    [Test]
    public void ARotation_KeepsTheUniqueIndexNetChangesUse()
    {
        RunScenario("DeployNetUix", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: false, extraColumn: false, primaryKey: false, uniqueIndex: true));
            ExecuteWithDeadlockRetry(cmd, "EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'DeployProbe', "
                                          + "@role_name = NULL, @supports_net_changes = 1, @index_name = N'IX_DeployProbe'");
            deploy(CdcTable(enableCdc: true, extraColumn: true, primaryKey: false, uniqueIndex: true));
            Assert.That(InstanceCount(cmd), Is.EqualTo(2), "the column change rotates");
            Assert.That(NewestInstanceNetChanges(cmd), Is.True, "and the new instance keeps net changes on the same index");
        });
    }

    // CdcIndexName is passed as @index_name, so net changes can identify rows by a unique index on a table with no
    // primary key -- a declaration that was refused before it existed. The XML ingest parses it separately.
    [TestCase(false)]
    [TestCase(true)]
    public void CdcIndexName_LetsNetChangesIdentifyRowsByAUniqueIndex_WithNoPrimaryKey(bool xmlIngest)
    {
        RunScenario("DeployCdcIdx", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false, netChanges: true, primaryKey: false, uniqueIndex: true,
                            cdcIndexName: "[IX_DeployProbe]"));
            Assert.That(NewestInstanceIndex(cmd), Is.EqualTo("IX_DeployProbe"), "the instance must identify rows by the declared index");
            Assert.That(NewestInstanceNetChanges(cmd), Is.True, "with net changes on");
        }, xmlIngest: xmlIngest);
    }

    // A CdcIndexName the newest instance does not use rotates, after the index exists: here it is declared in the same
    // deploy. Once rotated, the next deploy finds nothing to change.
    [Test]
    public void CdcIndexName_ChangedToAnotherIndex_RotatesOntoIt_AndThenConverges()
    {
        RunScenario("DeployCdcIdxRot", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            Assert.That(NewestInstanceIndex(cmd), Is.EqualTo("PK_DeployProbe"), "precondition: SQL Server chose the primary key");

            var declared = CdcTable(enableCdc: true, extraColumn: false, altUniqueIndexColumn: "[Id]", cdcIndexName: "[UX_DeployProbe]");
            deploy(declared);
            Assert.That(InstanceCount(cmd), Is.EqualTo(2), "a declared index the instance does not use rotates to a new instance");
            Assert.That(NewestInstanceIndex(cmd), Is.EqualTo("UX_DeployProbe"), "and the new instance uses it");

            deploy(declared);
            Assert.That(InstanceCount(cmd), Is.EqualTo(2), "once it is used, the next deploy must not rotate again");
        });
    }

    [Test]
    public void CdcIndexName_ChangedWhileBothInstancesAreInUse_IsRefusedBeforeAnythingChanges()
    {
        RunScenario("DeployCdcIdxCeil", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            deploy(CdcTable(enableCdc: true, extraColumn: true));
            Assert.That(InstanceCount(cmd), Is.EqualTo(2), "precondition: both capture-instance slots are in use");

            _nextDeployFails = true;
            deploy(CdcTable(enableCdc: true, extraColumn: true, altUniqueIndexColumn: "[Id]", cdcIndexName: "[UX_DeployProbe]"));
            var logged = _progressLog.ReceivedCalls().Concat(_errorLog.ReceivedCalls())
                .Select(c => c.GetArguments().FirstOrDefault()?.ToString() ?? "");
            Assert.That(logged.Any(m => m.Contains("CDC capture-instance limit reached") && m.Contains("CdcIndexName")), Is.True,
                "refused by the limit's own message");
            cmd.CommandText = "SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.DeployProbe') AND [name] = 'UX_DeployProbe'";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(0), "refused before the index was created");
        });
    }

    [TestCase("[UX_Missing]", null, "which is not one of its declared indexes")]
    [TestCase("[UX_DeployProbe]", "[A]", "which has a nullable key column")]
    public void CdcIndexName_ThatSqlServerWouldRefuse_IsRefusedByName_BeforeCdcIsEnabled(string cdcIndexName, string altColumn, string problem)
    {
        RunScenario("DeployCdcIdxBad", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false, altUniqueIndexColumn: altColumn, cdcIndexName: cdcIndexName));
            var logged = _progressLog.ReceivedCalls().Concat(_errorLog.ReceivedCalls())
                .Select(c => c.GetArguments().FirstOrDefault()?.ToString() ?? "");
            Assert.That(logged.Any(m => m.Contains("names CdcIndexName " + cdcIndexName.Trim('[', ']')) && m.Contains(problem)), Is.True,
                "the deploy must refuse by name, not fail inside sp_cdc_enable_table");
            Assert.That(IsTrackedByCdc(cmd), Is.False, "refused before CDC was enabled");
        }, expectFailure: true);
    }

    // SQL Server will not drop an index a capture instance uses, but only says so when the DROP runs, part-way through
    // the index work. It does allow a rename, leaving the instance naming an index that is gone and free to be dropped.
    // Both are refused before any index is touched.
    [TestCase("rename")]
    [TestCase("change")]
    public void AnIndexACaptureInstanceUses_IsRefusedBeforeItIsDroppedOrRenamed(string what)
    {
        RunScenario("DeployCdcIdxKeep", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));

            _nextDeployFails = true;
            deploy(what == "rename"
                ? CdcTable(enableCdc: true, extraColumn: false, primaryKeyName: "[PK_DeployProbe_Renamed]")
                : CdcTable(enableCdc: true, extraColumn: false, primaryKeyColumns: "[Id] DESC"));
            var logged = _progressLog.ReceivedCalls().Concat(_errorLog.ReceivedCalls())
                .Select(c => c.GetArguments().FirstOrDefault()?.ToString() ?? "");
            Assert.That(logged.Any(m => m.Contains("CDC identifies rows by an index this deploy would drop or rename")
                                        && m.Contains($"[PK_DeployProbe] ({(what == "rename" ? "renamed" : "dropped")}, named by dbo_DeployProbe)")), Is.True,
                "refused by its own message, naming the index, what would happen to it, and the capture instance");
            if (what == "rename")
                Assert.That(logged.Any(m => m.Contains("[PK_DeployProbe] (dropped")), Is.False, "a rename is not a drop");
            cmd.CommandText = "SELECT is_descending_key FROM sys.index_columns ic JOIN sys.indexes i ON i.[object_id] = ic.[object_id] AND i.index_id = ic.index_id "
                              + "WHERE i.[object_id] = OBJECT_ID('dbo.DeployProbe') AND i.[name] = 'PK_DeployProbe'";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(false), "the index must be left as it was, under its own name");
        });
    }

    // An index-only template renames and drops indexes in its own procedure, so it needs the same refusal.
    [TestCase(false)]
    [TestCase(true)]
    public void AnIndexACaptureInstanceUses_IsRefusedByAnIndexOnlyTemplate(bool xmlIngest)
    {
        RunScenario("DeployCdcIdxOnly", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            cmd.CommandText = """
                CREATE TABLE dbo.DeployProbe (Id INT NOT NULL CONSTRAINT PK_DeployProbe PRIMARY KEY, A INT NULL);
                EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'DeployProbe', @role_name = NULL;
                """;
            cmd.ExecuteNonQuery();

            _nextDeployFails = true;
            deploy(CdcTable(enableCdc: null, extraColumn: false, primaryKeyName: "[PK_DeployProbe_Renamed]"));
            var logged = _progressLog.ReceivedCalls().Concat(_errorLog.ReceivedCalls())
                .Select(c => c.GetArguments().FirstOrDefault()?.ToString() ?? "");
            Assert.That(logged.Any(m => m.Contains("CDC identifies rows by an index this deploy would drop or rename")
                                        && m.Contains("[PK_DeployProbe] (renamed, named by dbo_DeployProbe)")), Is.True,
                "refused by its own message before the index-only deploy renames the index");
            cmd.CommandText = "SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.DeployProbe') AND [name] = 'PK_DeployProbe'";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1), "the index must keep its name");
        }, templateExtra: ", \"IndexOnlyTableQuenches\": true", xmlIngest: xmlIngest);
    }

    // A new clustered index displaces the existing one whatever its name, even when the package no longer declares it
    // and is not set to drop it -- so the clustered index a capture instance uses is refused there too.
    [Test]
    public void ANewClusteredIndex_DisplacingTheOneACaptureInstanceUses_IsRefusedFirst()
    {
        RunScenario("DeployCdcIdxCx", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            // Not a primary key: a clustered one the package leaves out is kept, and refused by a message of its own.
            cmd.CommandText = """
                CREATE TABLE dbo.DeployProbe (Id INT NOT NULL, A INT NULL);
                CREATE UNIQUE CLUSTERED INDEX UX_ByHand ON dbo.DeployProbe (Id);
                EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'DeployProbe', @role_name = NULL, @index_name = N'UX_ByHand', @supports_net_changes = 1;
                """;
            cmd.ExecuteNonQuery();

            _nextDeployFails = true;
            deploy(CdcTable(enableCdc: null, extraColumn: false, primaryKey: false, clusteredIndexColumn: "[A]"));
            var logged = _progressLog.ReceivedCalls().Concat(_errorLog.ReceivedCalls())
                .Select(c => c.GetArguments().FirstOrDefault()?.ToString() ?? "");
            Assert.That(logged.Any(m => m.Contains("[UX_ByHand] (dropped, named by dbo_DeployProbe)")), Is.True,
                "refused by its own message before the clustered index is displaced");
            cmd.CommandText = "SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.DeployProbe') AND [name] = 'UX_ByHand'";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1), "the index must still be there");
        });
    }

    // The XML ingest (compatibility level below 130) is a separate batch with its own copy of every preflight step.
    [Test]
    public void ACdcTable_OnTheXmlIngestPath_GetsTheTemplateDefaultAndRotates()
    {
        RunScenario("DeployCdcXml", setupDatabase: CdcTestDatabase.EnableWithJobs, (deploy, db, cmd) =>
        {
            deploy(CdcTable(enableCdc: true, extraColumn: false));
            Assert.That(NewestInstanceNetChanges(cmd), Is.True, "the template default applies on the XML path too");
            deploy(CdcTable(enableCdc: true, extraColumn: true));
            Assert.That(NewestInstanceColumns(cmd), Is.EqualTo(new[] { "A", "B", "Id", "Twice" }));
            _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("forced by Target:CompatEncoding")));
        }, templateExtra: ", \"CdcSupportsNetChanges\": true", xmlIngest: true);
    }

    private static bool NewestInstanceNetChanges(IDbCommand cmd)
    {
        cmd.CommandText = @"SELECT TOP 1 supports_net_changes FROM cdc.change_tables
                            WHERE source_object_id = OBJECT_ID('dbo.DeployProbe') ORDER BY create_date DESC, [object_id] DESC";
        return Convert.ToBoolean(cmd.ExecuteScalar());
    }

    private static string NewestInstanceIndex(IDbCommand cmd)
    {
        cmd.CommandText = @"SELECT TOP 1 index_name FROM cdc.change_tables
                            WHERE source_object_id = OBJECT_ID('dbo.DeployProbe') ORDER BY create_date DESC, [object_id] DESC";
        return cmd.ExecuteScalar() as string;
    }

    private static int InstanceCount(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT COUNT(*) FROM cdc.change_tables WHERE source_object_id = OBJECT_ID('dbo.DeployProbe')";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static string[] NewestInstanceColumns(IDbCommand cmd)
    {
        cmd.CommandText = @"SELECT cc.column_name FROM cdc.captured_columns cc
                            WHERE cc.object_id = (SELECT TOP 1 ct.object_id FROM cdc.change_tables ct
                                                   WHERE ct.source_object_id = OBJECT_ID('dbo.DeployProbe')
                                                   ORDER BY ct.create_date DESC, ct.object_id DESC)
                            ORDER BY cc.column_name";
        using var reader = cmd.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names.ToArray();
    }
}
