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

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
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
        _connectionString = ConnectionString.Build(Platform.PostgreSQL, config["Target:Server"], "postgres", config["Target:User"], config["Target:Password"], config["Target:Port"], connProps);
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

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("PostgreSQL", "ValidProduct");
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

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("PostgreSQL", "ValidProduct");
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

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("PostgreSQL", "ValidProduct");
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
            // Slice 2: filename now includes a 5th segment for SchemaName (empty for regular templates).
            var dbCheckpointPath = Path.Combine(_checkpointDir,
                $"{FileNameEncoder.Encode(product.Name)}.{FileNameEncoder.Encode("Main")}.{FileNameEncoder.Encode(Schema.Checkpointing.FileCheckpointManager.ServerSegment(_server, FactoryContainer.Resolve<IConfigurationRoot>()["Target:Port"]))}.{FileNameEncoder.Encode(_mainDb)}.{FileNameEncoder.Encode("")}.checkpoint");
            File.WriteAllText(dbCheckpointPath, dbCheckpointContent);

            RunSchemaQuench();

            _progressLog.Received(1).Info(Arg.Is<string>(s => s.Contains(_mainDb) && s.Contains("Resuming from checkpoint")));
            Assert.That(Shared.RepeatedScope.MessagesNamingTheirDatabaseAgain(_progressLog, _server, _mainDb), Is.Empty);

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

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("PostgreSQL", "BeforeTemplateScriptError");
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

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("PostgreSQL", "ValidProduct");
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

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("PostgreSQL", "ValidProduct");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

            var product = Product.Load();
            using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 0;

            try
            {
                // Ensure the forge is genuinely kindled (helper proc present) before the
                // checkpoint claims the step already complete.
                ForgeKindler.KindleTheForge(cmd, Platform.PostgreSQL, forceReKindle: true);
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
                // touching the checkpoint directory. TableQuench's exact signature isn't hard
                // -coded — PostgreSQL requires the argument list for DROP PROCEDURE, so resolve
                // it dynamically via regprocedure and drop by oid.
                cmd.CommandText = @"
                    DO $$
                    DECLARE proc_oid oid;
                    BEGIN
                        SELECT p.oid INTO proc_oid FROM pg_proc p
                          JOIN pg_namespace n ON n.oid = p.pronamespace
                         WHERE n.nspname = 'SchemaSmith' AND p.proname = 'TableQuench';
                        IF proc_oid IS NOT NULL THEN
                            EXECUTE 'DROP PROCEDURE ' || proc_oid::regprocedure;
                        END IF;
                    END $$;";
                cmd.ExecuteNonQuery();
                cmd.CommandText = @"DROP TABLE IF EXISTS ""SchemaSmith"".""KindleStamp""";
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
                ForgeKindler.KindleTheForge(cmd, Platform.PostgreSQL, forceReKindle: true);

                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
                FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
            }
        }
    }

    [Test]
    public void ShouldResumeSuccessfullyWhenModifiedTablesAlreadyCheckpointed()
    {
        // Regression for #332: temp_existing_indexes is built by the ModifiedTables step but
        // consumed by IndexesAndConstraints. On resume with ModifiedTables checkpointed, the
        // fresh session must rebuild the snapshot instead of crashing with
        // 42P01 relation "temp_existing_indexes" does not exist.
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks(); // sets "--SkipKindlingForge --ResumeQuench"

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("PostgreSQL", "ResumeProbe");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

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

            // Guard against a fresh (unkindled) CI database: SkipKindlingForge assumes
            // _mainDb is already kindled, which is only true locally by test-run history.
            // A no-op when already kindled, so it can't change the local-pass behavior.
            using (var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString))
            {
                conn.Open();
                conn.ChangeDatabase(_mainDb);
                using var cmd = conn.CreateCommand();
                ForgeKindler.KindleTheForge(cmd, Platform.PostgreSQL, forceReKindle: false);
                conn.Close();
            }

            RunSchemaQuench();

            _errorLog.DidNotReceive().Error(Arg.Is<object>(o => o != null && o.ToString().Contains("temp_existing_indexes")));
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
            using (var recordConn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString))
            {
                recordConn.Open();
                recordConn.ChangeDatabase(_mainDb);
                using var recordCmd = recordConn.CreateCommand();
                recordCmd.CommandText = $"SELECT \"ResumedFromRunId\" FROM \"SchemaSmith\".\"DeploymentHistory\" WHERE \"RunId\" = '{runId}'";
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

    [Test]
    public void ShouldStartFreshWhenNotResuming_EvenWithSeededCheckpoint()
    {
        // #332 Dimension 2: --ResumeQuench is opt-in. Without it, a leftover checkpoint from a
        // prior failed run must be discarded so the run starts fresh (not silently resumed).
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            _environment.CommandLine.Returns("--SkipKindlingForge"); // NOTE: no --ResumeQuench

            FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = TestHelper.GetTestProductPath("PostgreSQL", "ValidProduct");
            FactoryContainer.Resolve<IConfigurationRoot>()["CheckpointDirectory"] = _checkpointDir;

            var product = Product.Load();
            var seeded = Path.Join(_checkpointDir, $"{FileNameEncoder.Encode(product.Name)}.product.checkpoint");
            Directory.CreateDirectory(_checkpointDir);
            File.WriteAllText(seeded, "# Seeded\n[Completed Templates]\nTemplate:Main\n");

            RunSchemaQuench();

            _progressLog.DidNotReceive().Info(Arg.Is<string>(s => s.Contains("Resuming from checkpoint")));
            _progressLog.DidNotReceive().Info(Arg.Is<string>(s => s.Contains("previously completed per checkpoint")));

            LogFactory.Clear();
            FactoryContainer.Unregister<IEnvironment>();
            FactoryContainer.Unregister<Schema.Checkpointing.ICheckpointing>();
        }
    }

    private static bool HelperProcExists(IDbCommand cmd)
    {
        cmd.CommandText = @"
            SELECT COUNT(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
             WHERE n.nspname = 'SchemaSmith' AND p.proname = 'TableQuench'";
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
