// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using log4net;
using log4net.Appender;
using log4net.Config;
using log4net.Repository;
using log4net.Repository.Hierarchy;
using Microsoft.Extensions.Configuration;
using Schema.Configuration;
using Schema.Isolators;

namespace Schema.Utility;

public static class ConfigHelper
{
    public static void ConfigureLog4Net()
    {
        var logRepository = LogManager.GetRepository(Assembly.GetEntryAssembly() ?? Assembly.GetCallingAssembly());
        GlobalContext.Properties["LogPath"] = ResolveLogPath();
        // Closes the appenders a previous configuration opened. A tool configures once per process, but a test
        // process runs Main many times, and the old file appenders kept the log files locked against the new ones.
        logRepository.ResetConfiguration();
        try
        {
            using var configStream = ResourceLoader.Load("Log4Net.config").ToStream();
            XmlConfigurator.Configure(logRepository, configStream);
        }
        catch
        {
            XmlConfigurator.Configure(logRepository); // use default config if not embedded
        }

        // Every logger, not the root: the tools' loggers are non-additive, so a root appender would see nothing.
        var counter = new WarningCounter();
        foreach (var logger in logRepository.GetCurrentLoggers())
            ((log4net.Repository.Hierarchy.Logger)logger).AddAppender(counter);

        // A reconfiguration once the settings are loaded (a test process runs Main many times) keeps the run's format.
        ApplyLogFormat(logRepository, FactoryContainer.Resolve<IConfigurationRoot>(), null);
    }

    /// <summary>
    /// LogFormat: json gives every appender one JSON object per line and swaps the coloured console for a plain one, so
    /// standard output carries nothing but those lines. text, the default, leaves the configuration as it is.
    /// </summary>
    internal static void ApplyLogFormat(ILoggerRepository repository, IConfiguration config, Action<string> warn)
    {
        var format = config?[SettingsKeys.LogFormat]?.Trim();
        JsonLogs = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(format) || format.Equals("text", StringComparison.OrdinalIgnoreCase)) return;
        if (!format.Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            warn?.Invoke($"LogFormat '{format}' is not recognized (text or json); logging as text.");
            return;
        }

        var layout = new JsonLayout();
        var plainConsoles = new Dictionary<IAppender, ConsoleAppender>();
        foreach (var logger in repository.GetCurrentLoggers().OfType<Logger>())
        {
            foreach (var appender in logger.Appenders.ToArray())
            {
                if (appender is ManagedColoredConsoleAppender)
                {
                    if (!plainConsoles.TryGetValue(appender, out var plain))
                    {
                        plain = new ConsoleAppender { Name = appender.Name, Layout = layout };
                        plain.ActivateOptions();
                        plainConsoles[appender] = plain;
                    }
                    logger.RemoveAppender(appender);
                    logger.AddAppender(plain);
                }
                else if (appender is AppenderSkeleton { Layout: not null } withLayout)
                {
                    withLayout.Layout = layout;
                }
            }
        }
        foreach (var replaced in plainConsoles.Keys) replaced.Close();
    }

    /// <summary>Whether this run's logs are JSON lines (LogFormat: json), so nothing else may be written to standard output.</summary>
    public static bool JsonLogs { get; private set; }

    // A host that starts the tool without a window (a runner, a CI agent, a service) gives it a hidden console on the OEM
    // code page, so a reader that takes the redirected output as UTF-8, as such hosts do, gets a garbled — or ─. A
    // console with a window keeps its code page, which the shell reading it expects, and a writer a caller installed
    // stays: only the system's own code-page writer of a redirected stream is replaced.
    private static void Utf8OutputWithoutAConsoleWindow()
    {
        if (!OperatingSystem.IsWindows() || NativeConsole.GetConsoleWindow() != IntPtr.Zero) return;
        if (Console.IsOutputRedirected && IsCodePageWriter(Console.Out))
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
        if (Console.IsErrorRedirected && IsCodePageWriter(Console.Error))
            Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
    }

    private static bool IsCodePageWriter(TextWriter writer) => writer.Encoding.CodePage is not (65001 or 1200);

    private static class NativeConsole
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        internal static extern IntPtr GetConsoleWindow();
    }

    private static void UseUtf8Console()
    {
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        }
        catch (IOException)
        {
            // No console to set it on: output goes wherever the host sends it, unchanged.
        }
    }

    public static string ResolveLogPath()
    {
        var toolDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // A value written with a space (`--LogPath ./logs`) leaves the switch empty; the argument check reports it, and
        // it needs a log to report into.
        var given = CommandLineParser.ValueOfSwitch("LogPath", null);
        var raw = string.IsNullOrWhiteSpace(given) ? toolDir : given;
        // Path.GetFullPath resolves a relative path against the process CWD (the invocation
        // directory) and leaves an absolute path unchanged — so the log4net property and the
        // log backup step below always agree on one absolute directory (#331).
        return Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    // NOTE: No Platform constant — unified tools read platform from Product.Platform

    /// <summary>
    /// A folder setting, trimmed, with a blank value meaning the current directory. Untrimmed, a value of spaces made
    /// SchemaTongs write into a folder named " " (which Windows tools cannot open) and DataTongs throw on it. Separators
    /// are the platform's throughout: every path built from the setting adds that one, and a mix is what got printed.
    /// </summary>
    public static string PathSetting(IConfiguration config, string key) =>
        config?[key]?.Trim() is { Length: > 0 } path ? path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar) : ".";

    // Keyed by the configuration it was built for, so a configuration a test registers directly never inherits one.
    private static readonly ConditionalWeakTable<IConfigurationRoot, string> MissingSettingsFiles = new();

    /// <summary>
    /// Stops the run on settings it cannot use, before anything connects: a <c>--ConfigFile</c> that does not exist.
    /// A <c>LogHygiene</c> block the tools cannot read is a warning, naming the key, since the run can go ahead.
    /// </summary>
    public static void CheckStartupSettings(IConfigurationRoot config, Action<string> warn)
    {
        if (config != null && MissingSettingsFiles.TryGetValue(config, out var missing))
            throw new RunFailedException(missing.Length == 0
                ? "--ConfigFile was given no file path. Nothing was run. Name a settings file, as in --ConfigFile:production.settings.json."
                : $"Settings file not found: {missing}. Nothing was run. A --ConfigFile path is read relative to the current directory.");

        foreach (var problem in LogHygieneOptions.Problems(config))
            warn?.Invoke(problem);
    }

    public static IConfigurationRoot GetAppSettingsAndUserSecrets(string app, Action<string> logLine)
    {
        lock (FactoryContainer.SharedLockObject)
        {
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            if (config != null) return config;
            Utf8OutputWithoutAConsoleWindow();

            // Config bootstrap must read the REAL current directory, not a mockable isolator:
            // tests register a mock IDirectory for other components, and a mock's null
            // GetCurrentDirectory() would break ConfigurationBuilder.SetBasePath here.
            var basePath = Directory.GetCurrentDirectory();
            var explicitFile = CommandLineParser.ValueOfSwitch("ConfigFile", null);
            // A bare --ConfigFile: names no file. It is reported at the startup check like a missing one; the default
            // file is not read in its place.
            var noPathGiven = explicitFile != null && string.IsNullOrWhiteSpace(explicitFile);
            var settingsFile = noPathGiven || explicitFile == null ? $"{app}.settings.json" : explicitFile;
            var builder = new ConfigurationBuilder()
                .SetBasePath(basePath);

            // The default file falls back to the tool's own folder (test runners may not set CWD to the output
            // directory). A file named with --ConfigFile never does: reading a same-named file from somewhere else
            // would run with settings nobody asked for.
            string missingFile = noPathGiven ? "" : null;
            if (!noPathGiven && !File.Exists(Path.GetFullPath(settingsFile, basePath)))
            {
                var appBasePath = AppContext.BaseDirectory;
                if (explicitFile != null) missingFile = Path.GetFullPath(settingsFile, basePath);
                else if (File.Exists(Path.Join(appBasePath, settingsFile))) builder.SetBasePath(appBasePath);
            }

            if (!noPathGiven) builder.AddJsonFile(settingsFile, optional: true);
            builder
#if DEBUG
                .AddUserSecrets(Assembly.GetCallingAssembly(), optional: true)
#endif
                .AddEnvironmentVariables("SmithySettings_")
                .AddInMemoryCollection(CommandLineParser.ConfigOverrides);

            config = builder.Build();
            if (missingFile != null) MissingSettingsFiles.AddOrUpdate(config, missingFile);
            FactoryContainer.Register(config);
            ApplyLogFormat(LogManager.GetRepository(Assembly.GetEntryAssembly() ?? Assembly.GetCallingAssembly()), config,
                message => LogFactory.GetLogger("ProgressLog").Warn(message));
            // JSON lines are UTF-8: a console left on the Windows code page would turn a message's — into -, or worse.
            if (JsonLogs) UseUtf8Console();
            logLine?.Invoke(app);

            ConfigurationLogger.LogCommandLine(config, logLine);
            ConfigurationLogger.LogConfiguration(config, logLine);

            return config;
        }
    }
}
