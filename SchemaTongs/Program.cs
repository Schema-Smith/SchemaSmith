// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using Schema.Domain;
using Schema.Isolators;
using Schema.Configuration;
using Schema.Utility;

namespace SchemaTongs;

public static class Program
{
    internal static readonly FirstRunSetting[] FirstRunSettings =
    [
        new(SettingsKeys.Source.Server, "the server to extract from"),
        new(SettingsKeys.Source.Platform, "SqlServer, PostgreSQL, MySQL or MariaDb"),
        new(SettingsKeys.Source.Database, "the database to extract"),
        new(SettingsKeys.Target.Platform, null)
    ];

    public static void Main(string[] args)
    {
        RunContext.Start("SchemaTongs");
        CommandLineParser.HandleCommonSwitches("SchemaTongs", ToolSpecificSwitches);
        if (GettingStarted.ShowIfUnconfigured("SchemaTongs", "extracts an existing database into a schema package", FirstRunSettings, args)) return;

        AppDomain.CurrentDomain.UnhandledException += UnhandledException;
        LogFactory.LogInitializer = ConfigHelper.ConfigureLog4Net;
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("SchemaTongs", LogFactory.GetLogger("ProgressLog").Info);
        try
        {
            CommandLineParser.RefuseUnrecognizedArguments(KnownArguments);
            SettingsContract.RefuseSectionSwitches(SettingsTool.SchemaTongs);
            ConfigHelper.CheckStartupSettings(config, LogFactory.GetLogger("ProgressLog").Warn);
        }
        catch (RunFailedException e)
        {
            LogBackup.FailedRunExit("SchemaTongs", e);
            return;
        }
        SettingsContract.WarnOnUnrecognizedKeys(config, SettingsTool.SchemaTongs, LogFactory.GetLogger("ProgressLog").Warn);
        SettingsContract.WarnOnUnreadSwitches(SettingsTool.SchemaTongs, KnownArguments, LogFactory.GetLogger("ProgressLog").Warn);

        if (CommandLineParser.ContainsSwitch("WriteSchemasOnly"))
        {
            int warnings;
            try
            {
                warnings = WriteSchemasOnly();
            }
            catch (RunFailedException e)
            {
                LogBackup.FailedRunExit("SchemaTongs", e);
                return;
            }
            LogBackup.BackupLogsAndExit("SchemaTongs", 0, warnings);
            return;
        }

        SchemaTongs tongs;
        try
        {
            tongs = new SchemaTongs(ResolvePlatform());
            tongs.PreFlightSourceVersion();   // fail fast on an unsupported source before kindling
            tongs.CastTemplate();
        }
        catch (RunFailedException e)
        {
            LogBackup.FailedRunExit("SchemaTongs", e);
            return;
        }
        // Matches SchemaQuench's partial-failure convention (exit 2): a table extraction failure no
        // longer aborts the run, so a clean exit code must not be the only signal a caller checks —
        // the package on disk can be short tables that failed and were skipped (see SchemaTongs.Failed).
        LogBackup.BackupLogsAndExit("SchemaTongs", tongs.ExitCode);
    }

    public static void UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        LogBackup.UnhandledExceptionLogger("SchemaTongs", e);
    }

    /// <summary>
    /// Regenerates the .json-schemas/*.schema validation files for an existing product
    /// without connecting to a database. Reads the platform from Product.json and writes
    /// the schemas on the fly from the current C# domain types. Returns how many warnings it printed, which go to the
    /// console rather than the log and so count toward ExitNonZeroOnWarning only through the exit call.
    /// </summary>
    internal static int WriteSchemasOnly()
    {
        var warnings = 0;
        void Warn(string warning)
        {
            warnings++;
            ConsoleOutput.Line($"WARNING: {warning}");
        }

        var config = FactoryContainer.ResolveOrCreate<Microsoft.Extensions.Configuration.IConfigurationRoot>();
        var productPath = config[SettingsKeys.ProductKeys.Path] ?? ".";
        var productFile = Path.Combine(productPath, "Product.json");

        if (!FileWrapper.GetFromFactory().Exists(productFile))
            throw new RunFailedException($"Product.json not found at '{productFile}'. Set 'Product:Path' to the product directory.");

        var product = Product.LoadForDisplay(productFile);
        ConsoleOutput.Line($"Regenerating .json-schemas for {product.Name} ({product.Platform})...");
        var results = RepositoryHelper.WriteSchemaFilesWithResults(productPath, product.Platform, Warn);

        // Say which of the three things happened. "Done." was true of every outcome, including the one
        // where nothing needed doing and the one where every schema in the package was rewritten -- on a
        // command whose entire output is that report.
        var created = results.Count(r => r.WasCreated);
        var updated = results.Count(r => r.WasUpdated);
        var unchanged = results.Count - created - updated;
        ConsoleOutput.Line(created == 0 && updated == 0
            ? $"Done. {unchanged} schema file(s) already current."
            : $"Done. {created} created, {updated} updated, {unchanged} already current.");

        // Generating the schemas is only half of what makes an editor validate: without a $schema
        // reference in each package file, the .json-schemas folder sits there and nothing reads it.
        var stamped = RepositoryHelper.StampSchemaRefs(productPath, product.Platform, Warn);
        ConsoleOutput.Line(stamped == 0
            ? "All package files already reference their schema."
            : $"Added a $schema reference to {stamped} package file(s).");
        return warnings;
    }

    internal static Platform ResolvePlatform()
    {
        var config = FactoryContainer.ResolveOrCreate<Microsoft.Extensions.Configuration.IConfigurationRoot>();
        var platformValue = config[SettingsKeys.Source.Platform] ?? config[SettingsKeys.Target.Platform];
        if (string.IsNullOrWhiteSpace(platformValue))
            throw new RunFailedException("Platform is required. Set 'Source:Platform' or 'Target:Platform' in SchemaTongs.settings.json.");

        return PlatformExtensions.ParsePlatform(platformValue);
    }

    private static readonly string[] KnownArguments = { "WriteSchemasOnly" };

    private static void ToolSpecificSwitches()
    {
        Console.WriteLine("  --WriteSchemasOnly               Regenerate .json-schemas for an existing product without connecting to a database.");
    }
}
