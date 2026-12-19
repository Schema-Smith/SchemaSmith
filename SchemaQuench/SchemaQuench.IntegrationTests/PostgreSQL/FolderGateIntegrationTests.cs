// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// Folder-gate (#260) engine-facing contract against a live PostgreSQL: PostgreSQL returns a native
/// <c>boolean</c> scalar, so this pins that <see cref="FolderGate.ShouldApply"/> interprets it
/// correctly. The folder-filtering / slot-rebuild logic itself is engine-agnostic (unit-covered).
/// </summary>
[Category("PostgreSQL")]
public class FolderGateIntegrationTests
{
    private readonly string _connectionString;

    public FolderGateIntegrationTests()
    {
        var config = FactoryContainer.Resolve<IConfigurationRoot>();
        var connProps = ConnectionString.ReadProperties(config, "Target:ConnectionProperties");
        _connectionString = ConnectionString.Build(Platform.PostgreSQL, config["Target:Server"], "postgres",
            config["Target:User"], config["Target:Password"], config["Target:Port"], connProps);
    }

    // A product script's RAISE NOTICE is logged as a template script's is: under VerboseLogging, and not otherwise.
    [TestCase("true", true)]
    [TestCase(null, false)]
    public void AProductScriptsNotices_AreLoggedUnderVerboseLogging(string verbose, bool logged)
    {
        lock (FactoryContainer.SharedLockObject)
        {
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            var scriptDir = Path.Join(Path.GetTempPath(), $"ProductNotice_{Guid.NewGuid():N}");
            config["SchemaPackagePath"] = TestHelper.GetTestProductPath("PostgreSQL", "ValidProduct");
            var wasVerbose = config["VerboseLogging"];
            config["VerboseLogging"] = verbose;
            var progress = new List<string>();
            var progressLog = Substitute.For<log4net.ILog>();
            progressLog.When(l => l.Info(Arg.Any<object>())).Do(ci => progress.Add($"{ci.Arg<object>()}"));
            LogFactory.Register("ProgressLog", progressLog);
            LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());
            try
            {
                Directory.CreateDirectory(scriptDir);
                var path = Path.Join(scriptDir, "notice.sql");
                File.WriteAllText(path, "DO $$ BEGIN RAISE NOTICE 'product script says hello'; END $$;");
                var folder = new ProductFolder { FolderPath = "Notices", QuenchSlot = ProductQuenchSlot.After };
                folder.Scripts.Add(SqlScript.Load(path, [], Platform.PostgreSQL));

                new ProductQuench().QuenchProductScripts([folder], "After Product", false);

                Assert.That(progress.Any(l => l.EndsWith("product script says hello")), Is.EqualTo(logged), string.Join(Environment.NewLine, progress));
            }
            finally
            {
                config["SchemaPackagePath"] = null;
                config["VerboseLogging"] = wasVerbose;
                LogFactory.Clear();
                if (Directory.Exists(scriptDir)) Directory.Delete(scriptDir, true);
            }
        }
    }

    // A product script that raises SHOULD NOT APPLY is skipped, as a template's is, and the scripts after it run.
    [Test]
    public void AProductScriptRaisingShouldNotApply_IsSkipped_AndTheNextRuns()
    {
        var (progress, errors) = RunProductScripts(
            ("1 skip.sql", "DO $$ BEGIN RAISE EXCEPTION 'SCHEMASMITH: SHOULD NOT APPLY'; END $$;"),
            ("2 next.sql", "DO $$ BEGIN RAISE NOTICE 'the next script ran'; END $$;"));

        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty, "a skipped script is not a failure");
            Assert.That(progress, Has.Some.Matches<string>(l => l.Contains("Skipped (ShouldNotApply)") && l.Contains("1 skip.sql")),
                string.Join(Environment.NewLine, progress));
            Assert.That(progress, Has.Some.EndsWith("the next script ran"));
        });
    }

    // {{ServerMajorVersion}} in a product script's body is its server's version, as in a template's script, so a
    // version gate can be written inside one.
    [Test]
    public void AProductScriptsServerMajorVersion_IsTheServers()
    {
        var (progress, errors) = RunProductScripts(
            ("version.sql", "DO $$ BEGIN RAISE NOTICE 'server version %', {{ServerMajorVersion}}; END $$;"));

        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        var expected = TargetVersionDetector.Detect(cmd, Platform.PostgreSQL).ServerComparable;
        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty, "the token resolves, so the script runs");
            Assert.That(progress, Has.Some.EndsWith($"server version {expected}"), string.Join(Environment.NewLine, progress));
        });
    }

    private static (List<string> Progress, List<string> Errors) RunProductScripts(params (string Name, string Sql)[] scripts)
    {
        lock (FactoryContainer.SharedLockObject)
        {
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            var scriptDir = Path.Join(Path.GetTempPath(), $"ProductScripts_{Guid.NewGuid():N}");
            config["SchemaPackagePath"] = TestHelper.GetTestProductPath("PostgreSQL", "ValidProduct");
            var wasVerbose = config["VerboseLogging"];
            config["VerboseLogging"] = "true";
            var progress = new List<string>();
            var errors = new List<string>();
            var progressLog = Substitute.For<log4net.ILog>();
            progressLog.When(l => l.Info(Arg.Any<object>())).Do(ci => progress.Add($"{ci.Arg<object>()}"));
            progressLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add($"{ci.Arg<object>()}"));
            LogFactory.Register("ProgressLog", progressLog);
            LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());
            try
            {
                Directory.CreateDirectory(scriptDir);
                var folder = new ProductFolder { FolderPath = "Scripts", QuenchSlot = ProductQuenchSlot.After };
                foreach (var (name, sql) in scripts)
                {
                    var path = Path.Join(scriptDir, name);
                    File.WriteAllText(path, sql);
                    folder.Scripts.Add(SqlScript.Load(path, [], Platform.PostgreSQL));
                }

                new ProductQuench().QuenchProductScripts([folder], "After Product", false);
                return (progress, errors);
            }
            finally
            {
                config["SchemaPackagePath"] = null;
                config["VerboseLogging"] = wasVerbose;
                LogFactory.Clear();
                if (Directory.Exists(scriptDir)) Directory.Delete(scriptDir, true);
            }
        }
    }

    [Test]
    public void FolderGate_LivePostgreSql_InterpretsBooleanPredicates()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        Assert.Multiple(() =>
        {
            Assert.That(FolderGate.ShouldApply(cmd, ""), Is.True, "Blank expression always applies.");
            Assert.That(FolderGate.ShouldApply(cmd, "SELECT true"), Is.True);
            Assert.That(FolderGate.ShouldApply(cmd, "SELECT false"), Is.False);
            Assert.That(
                FolderGate.ShouldApply(cmd, "SELECT version() ILIKE '%PostgreSQL%'"),
                Is.True, "A real native-boolean predicate evaluates true on PostgreSQL.");
        });
    }

    [Test]
    public void FolderGate_LivePostgreSql_EvaluatesResolvedScriptToken()
    {
        // #260 fix: a gate may reference a script token, which is resolved before evaluation.
        // Pre-fix the unresolved '{{EnvType}}' would never equal 'prod' and the gate would read false.
        var folder = new TemplateFolder
        {
            FolderPath = "EnvGated",
            QuenchSlot = TemplateQuenchSlot.Before,
            ShouldApplyExpression = "SELECT '{{EnvType}}' = 'prod'"
        };
        folder.LoadSqlFiles(NonexistentBasePath(), [new KeyValuePair<string, string>("EnvType", "prod")], Platform.PostgreSQL);

        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        Assert.That(FolderGate.ShouldApply(cmd, folder.ShouldApplyExpression), Is.True);
    }

    [Test]
    public void VersionTokens_CompatibilityLevelFallsBackToServerVersion()
    {
        // A1 parity: PostgreSQL has no compatibility-level concept, so detection returns a null
        // CompatibilityLevel and {{CompatibilityLevel}} falls back to the detected server version — a
        // gate comparing the two tokens is true. PostgreSQL returns a native boolean here.
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        var info = TargetVersionDetector.Detect(cmd, Platform.PostgreSQL);
        Assert.Multiple(() =>
        {
            Assert.That(info.CompatibilityLevel, Is.Null, "PostgreSQL has no compatibility-level concept.");
            Assert.That(info.ServerComparable, Is.GreaterThan(0));
        });

        var product = new Product { Name = "P", Platform = Platform.PostgreSQL };
        var template = new Template { Name = "T" };
        var folder = new TemplateFolder
        {
            FolderPath = "parity",
            QuenchSlot = TemplateQuenchSlot.Before,
            ShouldApplyExpression = "SELECT {{CompatibilityLevel}} = {{ServerMajorVersion}}"
        };
        folder.Scripts.Add(new SqlScript { Name = "parity.sql" });
        template.ScriptFolders.Add(folder);

        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false, Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true) }, null);
        quench.PrepareIterationContent();
        quench.PrepareVersionScriptTokens(info.ServerComparable, info.CompatibilityLevel);
        quench.ApplyFolderGates(cmd);

        Assert.That(quench.IterationBeforeScripts.Single().Name, Is.EqualTo("parity.sql"));
    }

    private static string NonexistentBasePath() =>
        Path.Combine(Path.GetTempPath(), "ss-folder-gate-" + Guid.NewGuid().ToString("N"));
}
