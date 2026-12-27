// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using Schema.Domain;
using Schema.Isolators;
using Schema.Configuration;
using Schema.Utility;
using Microsoft.Extensions.Configuration;

namespace DataTongs;

public static class Program
{
    internal static readonly FirstRunSetting[] FirstRunSettings =
    [
        new(SettingsKeys.Source.Server, "the server to extract from"),
        new(SettingsKeys.Source.Platform, "SqlServer, PostgreSQL, MySQL or MariaDb"),
        new(SettingsKeys.Source.Database, "the database holding the tables"),
        new(SettingsKeys.Target.Platform, null)
    ];

    public static void Main(string[] args)
    {
        RunContext.Start("DataTongs");
        CommandLineParser.HandleCommonSwitches("DataTongs", ToolSpecificSwitches);
        if (GettingStarted.ShowIfUnconfigured("DataTongs", "extracts table data into content files and merge scripts", FirstRunSettings, args)) return;

        AppDomain.CurrentDomain.UnhandledException += UnhandledException;
        LogFactory.LogInitializer = ConfigHelper.ConfigureLog4Net;
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("DataTongs", LogFactory.GetLogger("ProgressLog").Info);
        try
        {
            CommandLineParser.RefuseUnrecognizedArguments(KnownArguments);
            SettingsContract.RefuseSectionSwitches(SettingsTool.DataTongs);
            ConfigHelper.CheckStartupSettings(config, LogFactory.GetLogger("ProgressLog").Warn);
        }
        catch (RunFailedException e)
        {
            LogBackup.FailedRunExit("DataTongs", e);
            return;
        }
        SettingsContract.WarnOnUnrecognizedKeys(config, SettingsTool.DataTongs, LogFactory.GetLogger("ProgressLog").Warn);
        SettingsContract.WarnOnUnreadSwitches(SettingsTool.DataTongs, KnownArguments, LogFactory.GetLogger("ProgressLog").Warn);

        try
        {
            var tongs = new DataTongs(ResolvePlatform());
            tongs.CastData();
            LogBackup.BackupLogsAndExit("DataTongs", tongs.ExitCode);
        }
        catch (RunFailedException e)
        {
            LogBackup.FailedRunExit("DataTongs", e);
        }
    }

    public static void UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        LogBackup.UnhandledExceptionLogger("DataTongs", e);
    }

    internal static Platform ResolvePlatform()
    {
        var config = FactoryContainer.ResolveOrCreate<IConfigurationRoot>();
        var platformValue = config[SettingsKeys.Source.Platform] ?? config[SettingsKeys.Target.Platform];
        if (string.IsNullOrWhiteSpace(platformValue))
            throw new RunFailedException("Platform is required. Set 'Source:Platform' or 'Target:Platform' in DataTongs.settings.json.");

        return PlatformExtensions.ParsePlatform(platformValue);
    }

    private static readonly string[] KnownArguments = { "ConfigureDataDelivery" };

    private static void ToolSpecificSwitches()
    {
        Console.WriteLine("  --ConfigureDataDelivery          Write data delivery configuration into table JSON files after extraction.");
        Console.WriteLine("  --TemplatePath:<path>            Template root (containing Tables/) used by --ConfigureDataDelivery.");
        Console.WriteLine("  --DeliveryEncoding:<encoding>    Content-file encoding for extracted data: Json (default) | Xml. Both work on every source engine.");
    }
}
