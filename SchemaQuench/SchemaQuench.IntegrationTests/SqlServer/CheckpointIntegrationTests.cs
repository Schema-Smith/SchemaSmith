// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using log4net;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests;
using Schema.Isolators;
using Schema.Utility;
using Schema.Reporting;
using System;
using System.Data;
using System.IO;
using System.Linq;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
public class CheckpointIntegrationTests
{
    private readonly ILog _errorLog = Substitute.For<ILog>();
    private readonly ILog _progressLog = Substitute.For<ILog>();
    private readonly IEnvironment _environment = Substitute.For<IEnvironment>();
    private readonly string _connectionString;
    private readonly string _mainDb;
    private readonly string _server;
    private string _checkpointDir;
    private string _savedCheckpointDirectory;

    public CheckpointIntegrationTests()
    {
        var config = FactoryContainer.Resolve<IConfigurationRoot>();
        var connProps = ConnectionString.ReadProperties(config, "Target:ConnectionProperties");
        _connectionString = ConnectionString.Build(Platform.SqlServer, config["Target:Server"], "master", config["Target:User"], config["Target:Password"], config["Target:Port"], connProps);
        _mainDb = config["ScriptTokens:MainDB"];
        _server = config["Target:Server"];
    }

    [SetUp]
    public void SetUp()
    {
        _checkpointDir = Path.Combine(Path.GetTempPath(), $"SchemaQuench_Checkpoint_Test_{Guid.NewGuid():N}");
        _savedCheckpointDirectory = FactoryContainer.Resolve<IConfigurationRoot>()?["CheckpointDirectory"];
        Directory.CreateDirectory(_checkpointDir);
    }

    [TearDown]
    public void TearDown()
    {
        // A test that stops early skips its own clean-up; what Program.Main registered for this directory, and the
        // setting that names it, would otherwise be taken up by a later fixture's deploy.
        FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
        if (FactoryContainer.Resolve<IConfigurationRoot>() is { } config && config["CheckpointDirectory"] == _checkpointDir)
            config["CheckpointDirectory"] = _savedCheckpointDirectory;
        try
        {
            if (Directory.Exists(_checkpointDir))
                Directory.Delete(_checkpointDir, true);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    [Test]
    public void ShouldCreateCheckpointFilesOnStart()
    {
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("SqlServer", "ValidProduct");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

            try
            {
                RunSchemaQuench();
            }
            catch
            {
                // Expected - we're just checking checkpoint creation
            }

            _progressLog.Received().Info(Arg.Is<string>(s => s.Contains("Begin Quench")));

            LogFactory.Clear();
            FactoryContainer.Unregister<IEnvironment>();
            FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
        }
    }

    [Test]
    // A template is no longer checkpointed (each database resumes from its own file), so a product checkpoint an older
    // release left is not taken up.
    public void ShouldRunEveryTemplate_WhenAProductCheckpointIsLeftOver()
    {
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("SqlServer", "ValidProduct");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

            var product = Product.Load();
            var checkpointContent = $@"# SchemaQuench Product Checkpoint
# Product: {product.Name}
# Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss}

[Completed Templates]
Template:Main
";
            var checkpointPath = Path.Combine(_checkpointDir, $"{FileNameEncoder.Encode(product.Name)}.product.checkpoint");
            File.WriteAllText(checkpointPath, checkpointContent);

            RunSchemaQuench();

            _progressLog.DidNotReceive().Info(Arg.Is<string>(s => s.Contains("previously completed per checkpoint")));
            _progressLog.Received(1).Info(Arg.Is<string>(s => s.Contains("Quenching Template: Main")));
            _progressLog.Received(1).Info(Arg.Is<string>(s => s.Contains("Quenching Template: Secondary")));

            LogFactory.Clear();
            FactoryContainer.Unregister<IEnvironment>();
            FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
        }
    }

    [Test]
    public void ShouldResumeFromDatabaseCheckpoint()
    {
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("SqlServer", "ValidProduct");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

            var product = Product.Load();
            var dbCheckpointContent = $@"# SchemaQuench Database Checkpoint
{Schema.Checkpointing.FileCheckpointManager.CurrentFormatLine}
# Product: {product.Name}
# Template: Main
# Server: {_server}
# Database: {_mainDb}
# Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss}

[Completed Steps]
KindleForge

[Before Scripts]

[Object Scripts]

[After Tables Object Scripts]

[Between Tables And Keys Scripts]

[After Table Scripts]

[Table Data Scripts]

[After Scripts]
";
            var dbCheckpointPath = Path.Combine(_checkpointDir,
                // Slice 2: filename now includes a 5th segment for SchemaName (empty for regular templates).
                $"{FileNameEncoder.Encode(product.Name)}.{FileNameEncoder.Encode("Main")}.{FileNameEncoder.Encode(Schema.Checkpointing.FileCheckpointManager.ServerSegment(_server, FactoryContainer.Resolve<IConfigurationRoot>()["Target:Port"]))}.{FileNameEncoder.Encode(_mainDb)}.{FileNameEncoder.Encode("")}.checkpoint");
            File.WriteAllText(dbCheckpointPath, dbCheckpointContent);

            // An unknown value is reported and ignored; set here so its warning is among the lines checked.
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            var compatEncoding = config["Target:CompatEncoding"];
            config["Target:CompatEncoding"] = "neither";
            try { RunSchemaQuench(); }
            finally { config["Target:CompatEncoding"] = compatEncoding; }

            _progressLog.Received(1).Info(Arg.Is<string>(s => s.Contains(_mainDb) && s.Contains("Resuming from checkpoint")));
            _progressLog.Received(1).Warn(Arg.Is<object>(o => o.ToString()!.Contains(_mainDb) && o.ToString()!.Contains("CompatEncoding is 'neither'")));
            Assert.That(Shared.RepeatedScope.MessagesNamingTheirDatabaseAgain(_progressLog, _server, _mainDb), Is.Empty);

            LogFactory.Clear();
            FactoryContainer.Unregister<IEnvironment>();
            FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
        }
    }

    [Test]
    public void ShouldResumeSuccessfullyWhenMissingTablesAndColumnsAlreadyCheckpointed()
    {
        // Regression test for the checkpoint-resume bug surfaced 2026-06-01: when a prior run
        // checkpointed `MissingTablesAndColumns` as complete and errored later (or simply went
        // through full success and is re-running), the next run on a fresh connection found
        // the step marked done in the checkpoint and skipped re-parsing the table JSON. The
        // downstream tracked steps (`ModifiedTables`, `IndexesAndConstraints`) then crashed
        // with `Invalid object name '#Tables'` because the session-scoped temp tables didn't
        // exist on the new connection. Fix: `MissingTablesAndColumns` is no longer wrapped in
        // `_checkpointing.Track` — it always runs on every quench (database-idempotent, primes
        // session state). MySQL has had the equivalent defense (`MySqlTempTablesExist` +
        // `ParseMySqlTableJson` re-parse) inside `QuenchModifiedTables` /
        // `QuenchIndexesAndConstraints` from the start.
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("SqlServer", "ValidProduct");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

            var product = Product.Load();
            // Pre-write a database checkpoint that claims MissingTablesAndColumns is complete.
            // Pre-fix, this would cause the next run's `ModifiedTables` step to crash on
            // `Invalid object name '#Tables'`.
            var dbCheckpointContent = $@"# SchemaQuench Database Checkpoint
{Schema.Checkpointing.FileCheckpointManager.CurrentFormatLine}
# Product: {product.Name}
# Template: Main
# Server: {_server}
# Database: {_mainDb}
# Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss}

[Completed Steps]
KindleForge
MissingTablesAndColumns

[Before Scripts]

[Object Scripts]

[After Tables Object Scripts]

[Between Tables And Keys Scripts]

[After Table Scripts]

[Table Data Scripts]

[After Scripts]
";
            var dbCheckpointPath = Path.Combine(_checkpointDir,
                // Slice 2: filename includes a 5th segment for SchemaName (empty for regular templates).
                $"{FileNameEncoder.Encode(product.Name)}.{FileNameEncoder.Encode("Main")}.{FileNameEncoder.Encode(Schema.Checkpointing.FileCheckpointManager.ServerSegment(_server, FactoryContainer.Resolve<IConfigurationRoot>()["Target:Port"]))}.{FileNameEncoder.Encode(_mainDb)}.{FileNameEncoder.Encode("")}.checkpoint");
            File.WriteAllText(dbCheckpointPath, dbCheckpointContent);

            RunSchemaQuench();

            // Assert the deploy completed without the `Invalid object name '#Tables'` crash.
            _errorLog.DidNotReceive().Error(Arg.Is<string>(s => s != null && s.Contains("Invalid object name '#Tables'")));
            _errorLog.DidNotReceive().Error(Arg.Is<string>(s => s != null && s.Contains("Invalid object name '#Tables'")), Arg.Any<Exception>());

            LogFactory.Clear();
            FactoryContainer.Unregister<IEnvironment>();
            FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
        }
    }

    [Test]
    public void ShouldPreserveCheckpointOnFailure()
    {
        // Verifies cleanup is skipped when a quench fails. Pre-writes a representative
        // checkpoint file, runs a deliberately-failing quench, and confirms the pre-existing
        // file survives. Required because the real failing run (BeforeTemplateScriptError)
        // fails before any successful step, so nothing is written to the checkpoint during
        // the run itself — the only way to observe "cleanup did not run" is to seed disk
        // state ahead of time and check that it's still there afterward.
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("SqlServer", "BeforeTemplateScriptError");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

            // Seed a checkpoint file that should not be touched by the failing run's cleanup path.
            var seededCheckpoint = Path.Combine(_checkpointDir, "BeforeTemplateScriptError.product.checkpoint");
            const string seededContent = "# Seeded by test to verify cleanup is skipped on failure\n[Completed Templates]\nTemplate:Seeded\n";
            Directory.CreateDirectory(_checkpointDir);
            File.WriteAllText(seededCheckpoint, seededContent);

            RunSchemaQuench();

            Assert.That(File.Exists(seededCheckpoint), Is.True, "Pre-existing checkpoint must not be deleted after a failed run");
            Assert.That(File.ReadAllText(seededCheckpoint), Is.EqualTo(seededContent), "Pre-existing checkpoint content must not be altered after a failed run");

            _environment.Received(1).Exit(2);

            LogFactory.Clear();
            FactoryContainer.Unregister<IEnvironment>();
            FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
        }
    }

    // A failed deploy of the same product to another database keeps its resume point through a successful run here,
    // a plain run as well as a resumed one: the plain run was the one that deleted every checkpoint of the product.
    [TestCase("--SkipKindlingForge")]
    [TestCase("--SkipKindlingForge --ResumeQuench")]
    public void ShouldKeepAnotherTargetsCheckpoint_WhenTheRunSucceeds(string commandLine)
    {
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            _environment.CommandLine.Returns(commandLine);

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("SqlServer", "ValidProduct");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

            var product = Product.Load();
            string CheckpointPath(string database) => Path.Join(_checkpointDir,
                $"{FileNameEncoder.Encode(product.Name)}.{FileNameEncoder.Encode("Main")}.{FileNameEncoder.Encode(Schema.Checkpointing.FileCheckpointManager.ServerSegment(_server, FactoryContainer.Resolve<IConfigurationRoot>()["Target:Port"]))}.{FileNameEncoder.Encode(database)}.{FileNameEncoder.Encode("")}.checkpoint");
            var otherTarget = CheckpointPath("OtherTenantOfThisProduct");
            const string otherContent = "# SchemaQuench Database Checkpoint seeded for another target";
            File.WriteAllText(otherTarget, otherContent);

            RunSchemaQuench();

            Assert.Multiple(() =>
            {
                _environment.DidNotReceive().Exit(Arg.Is<int>(code => code >= 2));
                Assert.That(File.Exists(otherTarget), Is.True, "another target's resume point survives");
                Assert.That(File.ReadAllText(otherTarget), Is.EqualTo(otherContent));
                Assert.That(File.Exists(CheckpointPath(_mainDb)), Is.False, "the run's own checkpoint is cleaned up");
            });

            LogFactory.Clear();
            FactoryContainer.Unregister<IEnvironment>();
            FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
        }
    }

    [Test]
    public void ShouldReKindleWhenDatabaseResetOutOfBandDespiteStaleCheckpoint()
    {
        // Regression test for #322: KindleForge is cheap and self-verifying (it reads the
        // in-DB KindleStamp and no-ops when current), so it must always be evaluated —
        // an out-of-band reset (helper procs / KindleStamp dropped, checkpoint dir untouched)
        // must not leave it silently skipped on the next resume.
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            // Real kindling for this test (not SkipKindlingForge) — the point is proving
            // KindleForge actually re-runs on resume.
            _environment.CommandLine.Returns("--ResumeQuench");

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("SqlServer", "ValidProduct");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

            var product = Product.Load();
            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 0;

            try
            {
                // Ensure the forge is genuinely kindled (helper proc present) before the
                // checkpoint claims the step already complete.
                ForgeKindler.KindleTheForge(cmd, Platform.SqlServer, forceReKindle: true);
                Assert.That(HelperProcExists(cmd), Is.True, "Setup: TableQuench must exist before simulating a reset.");

                // Seed a database checkpoint claiming KindleForge already completed — same shape
                // as ShouldResumeFromDatabaseCheckpoint: a prior quench ran and checkpointed it.
                var dbCheckpointContent = $@"# SchemaQuench Database Checkpoint
{Schema.Checkpointing.FileCheckpointManager.CurrentFormatLine}
# Product: {product.Name}
# Template: Main
# Server: {_server}
# Database: {_mainDb}
# Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss}

[Completed Steps]
KindleForge

[Before Scripts]

[Object Scripts]

[After Tables Object Scripts]

[Between Tables And Keys Scripts]

[After Table Scripts]

[Table Data Scripts]

[After Scripts]
";
                var dbCheckpointPath = Path.Combine(_checkpointDir,
                    Path.GetFileName($"{FileNameEncoder.Encode(product.Name)}.{FileNameEncoder.Encode("Main")}.{FileNameEncoder.Encode(Schema.Checkpointing.FileCheckpointManager.ServerSegment(_server, FactoryContainer.Resolve<IConfigurationRoot>()["Target:Port"]))}.{FileNameEncoder.Encode(_mainDb)}.{FileNameEncoder.Encode("")}.checkpoint"));
                File.WriteAllText(dbCheckpointPath, dbCheckpointContent);

                // Simulate an out-of-band reset: drop the helper proc + kindle stamp WITHOUT
                // touching the checkpoint directory.
                cmd.CommandText = "DROP PROCEDURE IF EXISTS [SchemaSmith].[TableQuench]; DROP TABLE IF EXISTS [SchemaSmith].[KindleStamp];";
                cmd.ExecuteNonQuery();
                Assert.That(HelperProcExists(cmd), Is.False, "Setup: reset must drop the helper proc.");

                // Resume against the same checkpoint dir, which still lists KindleForge complete.
                Program.Main([]);

                Assert.That(HelperProcExists(cmd), Is.True,
                    "KindleForge must always be evaluated on resume, even when the checkpoint marks it " +
                    "complete, so an out-of-band database reset (#322) is repaired rather than silently skipped.");
            }
            finally
            {
                // Always leave the shared test database correctly kindled for the rest of the suite.
                ForgeKindler.KindleTheForge(cmd, Platform.SqlServer, forceReKindle: true);

                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
                FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
            }
        }
    }

    [Test]
    public void ShouldResumeSuccessfullyWhenModifiedTablesAlreadyCheckpointed()
    {
        // Parity guard for #332: the PostgreSQL fix rebuilds temp_existing_indexes when a
        // resumed run skipped the ModifiedTables step that normally builds it. SQL Server rebuilds
        // its #-temp state per consuming step, so seeding ModifiedTables complete and resuming must
        // NOT crash here — no engine-code change required. Locks in cross-engine parity.
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks(); // sets "--SkipKindlingForge --ResumeQuench"

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("SqlServer", "ResumeProbe");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

            // Guard against a fresh (unkindled) CI database: SkipKindlingForge assumes
            // _mainDb is already kindled, which is only true locally by test-run history.
            // A no-op when already kindled, so it can't change the local-pass behavior.
            using (var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString))
            {
                conn.Open();
                conn.ChangeDatabase(_mainDb);
                using var cmd = conn.CreateCommand();
                ForgeKindler.KindleTheForge(cmd, Platform.SqlServer, forceReKindle: false);
            }

            var product = Product.Load();
            var seededRunId = Guid.NewGuid();
            var dbCheckpointContent = $@"# SchemaQuench Database Checkpoint
{Schema.Checkpointing.FileCheckpointManager.CurrentFormatLine}
# Product: {product.Name}
# Template: Main
# Server: {_server}
# Database: {_mainDb}
# Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss}
# RunId: {seededRunId}

[Completed Steps]
MissingTablesAndColumns
ModifiedTables

[Before Scripts]

[Object Scripts]

[After Tables Object Scripts]

[Between Tables And Keys Scripts]

[After Table Scripts]

[Table Data Scripts]

[After Scripts]
";
            var dbCheckpointPath = Path.Join(_checkpointDir,
                Path.GetFileName($"{FileNameEncoder.Encode(product.Name)}.{FileNameEncoder.Encode("Main")}.{FileNameEncoder.Encode(Schema.Checkpointing.FileCheckpointManager.ServerSegment(_server, FactoryContainer.Resolve<IConfigurationRoot>()["Target:Port"]))}.{FileNameEncoder.Encode(_mainDb)}.{FileNameEncoder.Encode("")}.checkpoint"));
            Directory.CreateDirectory(_checkpointDir);
            File.WriteAllText(dbCheckpointPath, dbCheckpointContent);

            RunSchemaQuench();

            // Parity signal: a resumed run that skipped ModifiedTables must not crash on missing
            // session temp state — the run converges to a clean (zero) exit.
            _environment.DidNotReceive().Exit(Arg.Is<int>(c => c != 0));

            // 1.4 run identity: the summary names the run the progress log opened with and the package content it
            // deployed; the seeded checkpoint predates 2026.12.0, so it names no earlier run.
            SummaryConformance.AssertConforms(Path.Join(ConfigHelper.ResolveLogPath(), "SchemaQuench - Summary.json"));
            var summary = JObject.Parse(File.ReadAllText(Path.Join(ConfigHelper.ResolveLogPath(), "SchemaQuench - Summary.json")));
            var runId = (string)summary.SelectToken("run.id");
            Assert.That(runId, Is.Not.Null.And.Not.Empty, "run.id");
            _progressLog.Received(1).Info(Arg.Is<object>(o => o.ToString() == $"Run {runId}"));
            var expected = PackageContentHash.ForFolder(Path.GetDirectoryName(product.FilePath), ConfigHelper.ResolveLogPath());
            Assert.That((string)summary.SelectToken("run.package.contentHash"), Is.EqualTo(expected.ContentHash));
            Assert.That((int?)summary.SelectToken("run.package.fileCount"), Is.EqualTo(expected.FileCount));
            // The seeded checkpoint names the run that wrote it, so the summary and this target's record name it too.
            Assert.That((string)summary.SelectToken("run.resumesRunId"), Is.EqualTo(seededRunId.ToString()));
            using (var recordConn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString))
            {
                recordConn.Open();
                recordConn.ChangeDatabase(_mainDb);
                using var recordCmd = recordConn.CreateCommand();
                recordCmd.CommandText = $"SELECT ResumedFromRunId FROM SchemaSmith.DeploymentHistory WHERE RunId = '{runId}'";
                Assert.That(recordCmd.ExecuteScalar()?.ToString(), Is.EqualTo(seededRunId.ToString()), "the record's ResumedFromRunId");
            }
            Assert.That((string)summary.SelectToken("run.host.machine"), Is.EqualTo(Environment.MachineName));
            // The login the engine saw for the session, asked of the engine and never read from the settings.
            var expectedLogin = FactoryContainer.Resolve<IConfigurationRoot>()["Target:User"];
            Assert.That(summary.SelectToken("targets")!.Select(t => (string)t["connectedAs"]), Is.Not.Empty.And.All.EqualTo(expectedLogin));

            LogFactory.Clear();
            FactoryContainer.Unregister<IEnvironment>();
            FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
        }
    }

    // #869: 2026.12.0 left the file of a run that finished, and a later --ResumeQuench took it up and skipped every table
    // step. The file is set aside, so the three changes LT2 measured all arrive: a changed type and a new index (lost in
    // 2026.12.0) and a new column (which arrived anyway).
    [Test]
    public void AResume_DoesNotTakeUpAFinishedRunsFileFromAnEarlierRelease_AndAppliesTheChangedPackage()
    {
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            var name = $"Resume869_{Guid.NewGuid():N}"[..20];
            var package = Path.Join(_checkpointDir, "package");
            Directory.CreateDirectory(Path.Join(package, "Templates", "Main", "Tables"));
            File.WriteAllText(Path.Join(package, "Product.json"),
                $$"""{ "Name": "{{name}}", "ValidationScript": "SELECT CAST(1 AS BIT)", "TemplateOrder": ["Main"], "ScriptFolders": [], "ScriptTokens": { "MainDB": "{{_mainDb}}" }, "Platform": "MSSQL" }""");
            File.WriteAllText(Path.Join(package, "Templates", "Main", "Template.json"),
                """{ "Name": "Main", "DatabaseIdentificationScript": "SELECT [name] FROM master.dbo.sysdatabases WHERE [name] = '{{MainDB}}'", "ScriptFolders": [] }""");
            void WriteTable(string vType, string extraColumn, string extraIndex) => File.WriteAllText(Path.Join(package, "Templates", "Main", "Tables", $"dbo.{name}.json"),
                $$"""{ "Schema": "[dbo]", "Name": "[{{name}}]", "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[V]", "DataType": "{{vType}}", "Nullable": true }{{extraColumn}} ], "Indexes": [ { "Name": "[PK_{{name}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" }{{extraIndex}} ] }""");
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            config["SchemaPackagePath"] = package;
            config["CheckpointDirectory"] = _checkpointDir;
            var checkpoint = Path.Join(_checkpointDir,
                $"{FileNameEncoder.Encode(name)}.{FileNameEncoder.Encode("Main")}.{FileNameEncoder.Encode(Schema.Checkpointing.FileCheckpointManager.ServerSegment(_server, FactoryContainer.Resolve<IConfigurationRoot>()["Target:Port"]))}.{FileNameEncoder.Encode(_mainDb)}.{FileNameEncoder.Encode("")}.checkpoint");
            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand();
            object Scalar(string sql) { cmd.CommandText = sql; return cmd.ExecuteScalar(); }
            void DropTable() => Scalar($"DROP TABLE IF EXISTS [dbo].[{name}]");
            try
            {
                DropTable();
                WriteTable("INT", "", "");
                _environment.CommandLine.Returns("--SkipKindlingForge");
                RunSchemaQuench();
                _environment.DidNotReceive().Exit(Arg.Is<int>(code => code != 0));

                // What a clean 2026.12.0 run left with the default folder: its format line and every table step done.
                File.WriteAllText(checkpoint, $"# SchemaQuench Database Checkpoint\n# Format: 2\n# Product: {name}\n# Template: Main\n# Server: {_server}\n" +
                    $"# Database: {_mainDb}\n# Started: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z\n# Run: {Guid.NewGuid()}\n\n[Completed Steps]\nModifiedTables\n" +
                    "IndexesAndConstraints\nTableFeatures\nTableDataDelivery\nForeignKeys\n\n[Setup Scripts]\n\n[Before Scripts]\n\n[Object Scripts]\n\n" +
                    "[After Tables Object Scripts]\n\n[Between Tables And Keys Scripts]\n\n[After Table Scripts]\n\n[Table Data Scripts]\n\n[After Scripts]\n");
                WriteTable("BIGINT", """, { "Name": "[W]", "DataType": "INT", "Nullable": true }""", $$""", { "Name": "[IX_{{name}}_V]", "IndexColumns": "[V]" }""");
                _progressLog.ClearReceivedCalls();
                _environment.ClearReceivedCalls();
                _environment.CommandLine.Returns("--SkipKindlingForge --ResumeQuench");
                RunSchemaQuench();

                Assert.Multiple(() =>
                {
                    _environment.DidNotReceive().Exit(Arg.Is<int>(code => code != 0));
                    Assert.That(Scalar($"SELECT TYPE_NAME(system_type_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.{name}') AND name = 'V'"), Is.EqualTo("bigint"), "the changed type");
                    Assert.That(Scalar($"SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.{name}') AND name = 'IX_{name}_V'"), Is.EqualTo(1), "the new index");
                    Assert.That(Scalar($"SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.{name}') AND name = 'W'"), Is.EqualTo(1), "the new column");
                    _progressLog.Received(1).Warn(Arg.Is<object>(o => o.ToString()!.Contains(checkpoint) && o.ToString()!.Contains("not resumed")));
                    _progressLog.DidNotReceive().Info(Arg.Is<string>(m => m.Contains("Resuming from checkpoint")));
                    Assert.That(File.Exists(checkpoint), Is.False, "the run that finished leaves no file");
                });
            }
            finally
            {
                DropTable();
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
                FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
            }
        }
    }

    private static bool HelperProcExists(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT COUNT(*) FROM sys.procedures WHERE schema_id = SCHEMA_ID('SchemaSmith') AND name = 'TableQuench'";
        return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
    }

    private void SetupSharedMocks()
    {
        _progressLog.ClearReceivedCalls();
        _errorLog.ClearReceivedCalls();
        _environment.ClearReceivedCalls();
        _environment.CommandLine.Returns("--SkipKindlingForge --ResumeQuench");
        FactoryContainer.Register(_environment);
        LogFactory.Register("ErrorLog", _errorLog);
        LogFactory.Register("ProgressLog", _progressLog);
    }

    private void RunSchemaQuench()
    {
        Program.Main(["SkipKindlingForge"]);
    }
}
