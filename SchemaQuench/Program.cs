// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using Microsoft.Extensions.Configuration;
using Schema.DataAccess;
using Schema.Checkpointing;
using Schema.Domain;
using Schema.Isolators;
using Schema.Configuration;
using Schema.Utility;
using SchemaQuench.Reporting;
using Schema.Validation;

namespace SchemaQuench;

public static class Program
{
    internal static readonly FirstRunSetting[] FirstRunSettings =
    [
        new(SettingsKeys.Target.Server, "the server to deploy to"),
        new(SettingsKeys.SchemaPackagePath, "the folder that holds your package's Product.json")
    ];

    public static void Main(string[] args)
    {
        RunContext.Start("SchemaQuench");
        CommandLineParser.HandleCommonSwitches("SchemaQuench", ToolSpecificSwitches);
        // Before the first-run screen and the settings: it needs neither.
        if (CommandLineParser.ContainsSwitch("WriteSummarySchema"))
        {
            WriteSummarySchema(CommandLineParser.ValueOfSwitch("WriteSummarySchema"));
            return;
        }
        if (GettingStarted.ShowIfUnconfigured("SchemaQuench", "deploys a schema package to a database", FirstRunSettings, args)) return;

        var skipKindlingForge = SkipsKindling(args);
        AppDomain.CurrentDomain.UnhandledException += UnhandledException;
        // A deploy stopped with Ctrl-C (or a termination signal) ends its own MySQL and MariaDB sessions on the way out: one
        // whose statement waits on a lock would otherwise go on holding the deploy lock, refusing the next deploy.
        Console.CancelKeyPress += (_, _) => Schema.DataAccess.LiveDeploySessions.EndAll();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Schema.DataAccess.LiveDeploySessions.EndAll();
        LogFactory.LogInitializer = ConfigHelper.ConfigureLog4Net;
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("SchemaQuench", LogFactory.GetLogger("ProgressLog").Info);
        try
        {
            CommandLineParser.RefuseUnrecognizedArguments(KnownArguments);
            SettingsContract.RefuseSectionSwitches(SettingsTool.SchemaQuench);
            ConfigHelper.CheckStartupSettings(config, LogFactory.GetLogger("ProgressLog").Warn);
        }
        catch (RunFailedException e)
        {
            LogBackup.FailedRunExit("SchemaQuench", e);
            return;
        }
        SettingsContract.WarnOnUnrecognizedKeys(config, SettingsTool.SchemaQuench, LogFactory.GetLogger("ProgressLog").Warn);
        SettingsContract.WarnOnUnreadSwitches(SettingsTool.SchemaQuench, KnownArguments, LogFactory.GetLogger("ProgressLog").Warn);
        // TRANSITIONAL (ScrubArtifacts, deprecated in 2.8, #576): delete two releases past 2.8 GA with SettingsKeys.ScrubArtifacts.
        if (!string.IsNullOrWhiteSpace(config[SettingsKeys.ScrubArtifacts]))
            LogFactory.GetLogger("ProgressLog").Warn("ScrubArtifacts is deprecated and does nothing: debug SQL is written only with WriteDebugSql, " +
                                                     "and holds the real values. Remove the setting.");

        RegisterCheckpointing();

        // Checked before ProductQuench is constructed: ProductQuench's constructor eagerly calls
        // Product.Load(), which throws on a malformed package — that would crash Main before this
        // gate ever ran. --Validate does its own loading via PackageLoader so a load failure is
        // reported as a finding (SS-LOAD-001) instead of an unhandled exception.
        if (CommandLineParser.ContainsSwitch("Validate"))
        {
            var validator = new SchemaPackageValidator(LoadPackageToValidate, ValidationCheckRegistry.Default(LogHygieneOptions.FromConfiguration(config)));
            var result = validator.Validate(config[SettingsKeys.SchemaPackagePath] ?? ".");
            foreach (var line in ValidationReporter.Render(result.Findings))
                LogFactory.GetLogger("ProgressLog").Info(line);
            LogBackup.BackupLogsAndExit("SchemaQuench", result.HasErrors ? 2 : 0,
                System.Linq.Enumerable.Count(result.Findings, f => f.Severity == Schema.Validation.Severity.Warning));
            return;
        }

        ProductQuench productQuench;
        try
        {
            productQuench = new ProductQuench();
        }
        catch (RunFailedException e)
        {
            LogBackup.FailedRunExit("SchemaQuench", e);
            return;
        }

        var testConnection = CommandLineParser.ContainsSwitch("TestConnection");
        var previewTargets = CommandLineParser.ContainsSwitch("PreviewTargets");
        if (testConnection || previewTargets)
        {
            bool ok;
            try
            {
                ok = productQuench.RunPreFlight(previewTargets);
            }
            catch (RunFailedException e)
            {
                LogBackup.FailedRunExit("SchemaQuench", e);
                return;
            }
            LogBackup.BackupLogsAndExit("SchemaQuench", ok ? 0 : 2);
            return;
        }

        // --ResumeQuench is opt-in (#332): without it a run takes up no checkpoint, and discards each of its own targets'
        // as it reaches them. Another target's resume point, left by a failed run of the same product, is kept.

        try
        {
            productQuench.QuenchProduct(skipKindlingForge);
        }
        catch (RunFailedException e)
        {
            // A failed validation, product script, version check or refused target: the run is over, the user can fix
            // it, and checkpoints stay for --ResumeQuench. First, so a failure that names the server it could not reach keeps
            // that message when a connection error is inside it.
            LogBackup.FailedRunExit("SchemaQuench", e);
            return;
        }
        catch (Exception e) when (ConnectionLostClassifier.IsConnectionLost(e))
        {
            // Last-resort net for a mid-deploy drop that escapes the per-server/per-database seams
            // (which name the specific server): surface the disconnect message instead of a raw
            // AppDomain stack. The failing server is not reliably known here, so the message stays
            // generic ("the target server") rather than falsely asserting the primary. Non-connection
            // exceptions still reach the AppDomain UnhandledException handler unchanged.
            LogFactory.GetLogger("ProgressLog").Error(ConnectionLostMessage.Build(null, "deployment"));
            LogFactory.GetLogger("ErrorLog").Error("Lost connection during deployment", e);
            LogBackup.BackupLogsAndExit("SchemaQuench", 2);
            return;
        }

        // Clean up checkpoint files only on a clean success — a failed run must preserve
        // checkpoints so the next invocation can resume.
        if (!productQuench.Failed)
        {
            // A preview took up no checkpoint, so a failed deploy's resume point is still the real run's to use.
            if (!productQuench.IsWhatIfOnly) CleanupCheckpoints(productQuench.Checkpointing);
            // #576: a clean run leaves none of its debug files behind; a drift check that finished is one.
            ResolvedSqlArtifactWriter.DeleteOwned(DebugSql.ArtifactDirectory, o => o.Run == ResolvedSqlArtifactWriter.RunId);
            if (productQuench.IsDrift)
            {
                LogBackup.BackupLogsAndExit("SchemaQuench", productQuench.ExitCode);
                return;
            }
            // 1 when a feature was downgraded on a target that lacks it: the deploy finished, but not everything the
            // package declares is in place. The summary lists each downgrade.
            LogBackup.BackupLogsAndExit("SchemaQuench", productQuench.ExitCode);
        }
        else
        {
            // Continue mode: some work units failed but the run was not aborted mid-template.
            // Exit with code 2 to signal partial failure to the caller.
            LogBackup.BackupLogsAndExit("SchemaQuench", 2);
        }
    }

    public static void UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        LogBackup.UnhandledExceptionLogger("SchemaQuench", e);
    }

    /// <summary>
    /// Registers an ICheckpointing implementation in FactoryContainer using
    /// --CheckpointDirectory (or the CheckpointDirectory config key) when provided.
    /// Without either, ProductQuench falls back to FileCheckpointManager.GetFromFactory()
    /// which uses a default temp directory.
    /// </summary>
    private static LoadedPackage LoadPackageToValidate()
    {
        var package = PackageLoader.LoadPackage();
        ConfigurationLogger.LogUnusedTokenOverrides(package.Product, LogFactory.GetLogger("ProgressLog").Info);
        return package;
    }

    private static void RegisterCheckpointing()
    {
        var dir = CommandLineParser.ValueOfSwitch("CheckpointDirectory");
        if (string.IsNullOrWhiteSpace(dir))
            dir = FactoryContainer.Resolve<IConfigurationRoot>()?[SettingsKeys.CheckpointDirectory];
        if (!string.IsNullOrWhiteSpace(dir))
            FactoryContainer.Register<ICheckpointing>(new FileCheckpointManager(dir));
    }

    // The run's own manager: with no checkpoint directory set, the factory builds a new one on each call, which knows no target.
    private static void CleanupCheckpoints(ICheckpointing checkpointing)
    {
        try
        {
            checkpointing.DeleteCheckpointsOfThisRun(Product.Load().Name);
        }
        catch
        {
            // Product failed to load or no checkpointing registered — nothing to clean.
        }
    }

    private static readonly string[] KnownArguments =
    {
        "SkipKindlingForge", "Validate", "TestConnection", "PreviewTargets", "ResumeQuench", "ForceReKindle", "WhatIf", "WriteDebugSql", "Drift",
        "verbose", "ExitZeroOnDowngrade"
    };

    // The bare word (the older form, and how a host passes it) or the switch.
    internal static bool SkipsKindling(string[] args) =>
        args.Contains("SkipKindlingForge") || CommandLineParser.ContainsSwitch("SkipKindlingForge");

    private static void WriteSummarySchema(string path)
    {
        var environment = EnvironmentWrapper.GetFromFactory();
        if (string.IsNullOrWhiteSpace(path))
        {
            Console.Error.WriteLine("--WriteSummarySchema needs a file to write: --WriteSummarySchema:<path>");
            environment.Exit(2);
            return;
        }
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory)) DirectoryWrapper.GetFromFactory().CreateDirectory(directory);
            FileWrapper.GetFromFactory().WriteAllText(path, DeploymentSummarySchema.Render());
            Console.WriteLine($"Deployment summary schema {DeploymentSummaryAssembler.SchemaVersion} written: {path}");
            environment.Exit(0);
        }
        catch (IOException e)
        {
            Console.Error.WriteLine($"Could not write the deployment summary schema to {path}: {e.Message}");
            environment.Exit(2);
        }
        catch (UnauthorizedAccessException e)
        {
            Console.Error.WriteLine($"Could not write the deployment summary schema to {path}: {e.Message}");
            environment.Exit(2);
        }
    }

    private static void ToolSpecificSwitches()
    {
        Console.WriteLine("  --WriteSummarySchema:<path>      Write the JSON Schema of this version's deployment summary (Summary.json) to <path>, then exit.");
        Console.WriteLine("  --Validate                       Statically validate the schema package (no database connection), then exit.");
        Console.WriteLine("  --TestConnection                 Validate server connection(s) + minimum version, then exit. No deployment.");
        Console.WriteLine("  --PreviewTargets                 Validate, then list the databases/schemas each template would target (read-only). No deployment.");
        Console.WriteLine("  --ResumeQuench                   Resume from an existing checkpoint if one is present.");
        Console.WriteLine("  --CheckpointDirectory:<path>     Directory for checkpoint files (default: %TEMP%/schemaquench-checkpoints).");
        Console.WriteLine("  --ForceReKindle                  Re-deploy the SchemaSmith helper procedures this run even if the in-database kindle stamp is current.");
        Console.WriteLine("  --SkipKindlingForge              Do not install or update the SchemaSmith helpers this run (as KindleTheForge: false).");
        Console.WriteLine("  --verbose                        Log more of what the run does (same as the VerboseLogging setting).");
        Console.WriteLine("  --ExitZeroOnDowngrade            Exit 0, not 1, when the run finished but downgraded a feature the target lacks (also the setting).");
        Console.WriteLine("  --WhatIf                         Dry run: report what would change and change nothing of yours (same as the WhatIfONLY setting).");
        Console.WriteLine("  --WhatIfDetail:<mode>            WhatIf console verbosity: concise | normal (default) | verbose. Concise collapses each section's per-script lines into per-category counts. Does not affect the WhatIf summary file.");
        Console.WriteLine("  --Drift                          Read-only: does each target match the package? Exit 0 no drift, 5 drift, 2 a target could not be checked.");
        Console.WriteLine("  --DriftFailOn:<list>             What --Drift counts: create, modify, drop and/or object types (table, column, index, ..., modules, migrations). Default: create,modify,drop,modules.");
        Console.WriteLine("  --Tables:<list>                  --Drift or --WhatIf checks only these tables (Name or Schema.Name, comma list; same as Target:Tables). No scripts, views, types or data.");
        Console.WriteLine("  --report:<basepath>              Write the deployment summary to <basepath>.json and <basepath>.md instead of the log directory. Give the path without an extension.");
        Console.WriteLine("  --WriteDebugSql                  Write the resolved SQL of each step to ArtifactPath (same as the WriteDebugSql setting). Holds real values; local debugging only.");
    }
}
