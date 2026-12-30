// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using log4net;
using log4net.Appender;
using log4net.Config;
using log4net.Repository;
using log4net.Repository.Hierarchy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Schema.Configuration;
using Schema.Isolators;

namespace Schema.Utility;

public static class ConfigHelper
{
    /// <summary>
    /// Empty when this run writes the usual log names; <c>.&lt;process id&gt;</c> when another run writing to the same log
    /// folder holds them, so the two runs' logs and archives stay apart.
    /// </summary>
    public static string LogSuffix { get; internal set; } = "";

    public static void ConfigureLog4Net()
    {
        var logRepository = LogManager.GetRepository(Assembly.GetEntryAssembly() ?? Assembly.GetCallingAssembly());
        var logPath = ResolveLogPath();
        GlobalContext.Properties["LogPath"] = logPath;
        // Closes the appenders a previous configuration opened. A tool configures once per process, but a test
        // process runs Main many times, and the old file appenders kept the log files locked against the new ones.
        logRepository.ResetConfiguration();
        string configText = null;
        try
        {
            configText = ResourceLoader.Load("Log4Net.config");
        }
        catch (FileLoadException)
        {
            // Not embedded: the default configuration below.
        }

        var logFiles = ConfiguredLogFiles(configText, logPath);
        RemoveLogsOfEndedRuns(logFiles);
        LogSuffix = logFiles.Any(f => IsHeldByAnotherProcess(f + ".log")) ? "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) : "";
        GlobalContext.Properties["LogSuffix"] = LogSuffix;
        try
        {
            using var configStream = configText.ToStream();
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

        if (LogSuffix.Length > 0)
            LogManager.GetLogger(logRepository.Name, "ProgressLog")
                .Info($"Another run is writing its logs in {logPath}; this run's logs there end in {LogSuffix}.log.");
    }

    // The log files the configuration names, without the run suffix: "<LogPath>/SchemaQuench - Progress" and the rest.
    private static List<string> ConfiguredLogFiles(string configText, string logPath) =>
        configText == null
            ? []
            : Regex.Matches(configText, @"%property\{LogPath\}/(?<name>[^""%]+)%property\{LogSuffix\}\.log")
                .Select(m => Path.Join(logPath, m.Groups["name"].Value)).Distinct().ToList();

    // Linux and macOS let a held file be deleted and opened again; .NET's FileShare.None takes an advisory lock there that
    // another .NET process's open log refuses, so this answers the same on every platform.
    private static bool IsHeldByAnotherProcess(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Not ours to write: log4net will say so, as before.
            return false;
        }
    }

    // A run that took a suffix leaves its logs behind once archived; one whose process has ended no longer holds them.
    private static void RemoveLogsOfEndedRuns(List<string> logFiles)
    {
        RemoveOldSummaries(logFiles.Select(Path.GetDirectoryName).Distinct());
        foreach (var logFile in logFiles)
        {
            var directory = Path.GetDirectoryName(logFile);
            if (directory == null || !Directory.Exists(directory)) continue;
            foreach (var path in Directory.GetFiles(directory, Path.GetFileName(logFile) + ".*.log", SearchOption.TopDirectoryOnly))
            {
                if (!Regex.IsMatch(Path.GetFileName(path), @"\.\d+\.log$") || IsHeldByAnotherProcess(path)) continue;
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    // Still held: that run is still going.
                }
                catch (UnauthorizedAccessException)
                {
                    // Left as it is.
                }
            }
        }
    }

    // Such a run's deployment summary is read after the run has ended, so it stays a day.
    private static void RemoveOldSummaries(IEnumerable<string> directories)
    {
        foreach (var path in directories.Where(Directory.Exists).SelectMany(d => Directory.GetFiles(d, "SchemaQuench - Summary.*", SearchOption.TopDirectoryOnly)))
        {
            if (!Regex.IsMatch(Path.GetFileName(path), @"\.\d+\.(json|md)$") || File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-1)) continue;
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Left as it is.
            }
            catch (UnauthorizedAccessException)
            {
                // Left as it is.
            }
        }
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
    // code page, and Git Bash gives it one with a window, yet both read the redirected output as UTF-8, so a — or ─
    // arrived garbled. PowerShell and the Command Prompt read the console's code page, so for them it stays. A writer a
    // caller installed stays too: only the system's own code-page writer of a redirected stream is replaced.
    private static void Utf8OutputForReadersOfUtf8()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (Console.IsOutputRedirected && IsCodePageWriter(Console.Out) && ReaderExpectsUtf8(NativeConsole.StandardOutput))
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
        if (Console.IsErrorRedirected && IsCodePageWriter(Console.Error) && ReaderExpectsUtf8(NativeConsole.StandardError))
            Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
    }

    private static bool IsCodePageWriter(TextWriter writer) => writer.Encoding.CodePage is not (65001 or 1200);

    // The runtime of Git Bash names its pipes by its installation's key, as in \1888ae32e00d56aa-78504-pipe-nt-0x2 and
    // \msys-1888ae32e00d56aa-pty0-to-master. MSYSTEM alone does not decide for a pipe: a PowerShell started in Git Bash
    // inherits it and still reads the code page. A file has no such name, so there it does.
    private static readonly Regex GitBashPipe =
        new(@"^\\(?:(?:msys|cygwin)-)?[0-9a-f]{16}-(?:\d+-)?(?:pipe|pty\d+)-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool ReaderExpectsUtf8(int standardHandle)
    {
        if (NativeConsole.GetConsoleWindow() == IntPtr.Zero) return true;
        var handle = NativeConsole.GetStdHandle(standardHandle);
        return NativeConsole.GetFileType(handle) switch
        {
            NativeConsole.DiskFile => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MSYSTEM")),
            NativeConsole.Pipe => NativeConsole.PipeName(handle) is { } name && GitBashPipe.IsMatch(name),
            _ => false,
        };
    }

    private static class NativeConsole
    {
        internal const int StandardOutput = -11;
        internal const int StandardError = -12;
        internal const uint DiskFile = 1;
        internal const uint Pipe = 3;
        private const int FileNameInfo = 2;

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        internal static extern IntPtr GetConsoleWindow();

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        internal static extern IntPtr GetStdHandle(int standardHandle);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        internal static extern uint GetFileType(IntPtr handle);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        private static extern int GetFileInformationByHandleEx(IntPtr handle, int infoClass, byte[] info, int size);

        // FILE_NAME_INFO: the name's length in bytes, then the name. Null when Windows does not give one.
        internal static string PipeName(IntPtr handle)
        {
            var info = new byte[4 + 2 * 1024];
            if (GetFileInformationByHandleEx(handle, FileNameInfo, info, info.Length) == 0) return null;
            var length = Math.Min(BitConverter.ToInt32(info, 0), info.Length - 4);
            return System.Text.Encoding.Unicode.GetString(info, 4, length);
        }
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
    private static readonly ConditionalWeakTable<IConfigurationRoot, object> WithoutSettingsFile = new();

    /// <summary>Whether a tool built this configuration and found no settings file to read.</summary>
    internal static bool ReadNoSettingsFile(IConfigurationRoot config) => config != null && WithoutSettingsFile.TryGetValue(config, out _);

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
            Utf8OutputForReadersOfUtf8();

            // Config bootstrap must read the REAL current directory, not a mockable isolator:
            // tests register a mock IDirectory for other components, and a mock's null
            // GetCurrentDirectory() would break ConfigurationBuilder.SetBasePath here.
            var basePath = Directory.GetCurrentDirectory();
            var explicitFile = CommandLineParser.ValueOfSwitch("ConfigFile", null);
            // A bare --ConfigFile: names no file. It is reported at the startup check like a missing one; the default
            // file is not read in its place.
            var noPathGiven = explicitFile != null && string.IsNullOrWhiteSpace(explicitFile);
            var settingsFile = noPathGiven || explicitFile == null ? $"{app}.settings.json" : explicitFile;
            var settingsPath = Path.GetFullPath(settingsFile, basePath);
            var builder = new ConfigurationBuilder();

            // The default file falls back to the tool's own folder (test runners may not set CWD to the output
            // directory). A file named with --ConfigFile never does: reading a same-named file from somewhere else
            // would run with settings nobody asked for.
            string missingFile = noPathGiven ? "" : null;
            if (!noPathGiven && !File.Exists(settingsPath))
            {
                if (explicitFile != null) missingFile = settingsPath;
                else settingsPath = Path.Join(AppContext.BaseDirectory, settingsFile);
            }

            // Given a relative path, the library treats a file above its base folder as absent, and by default it does so with
            // a hidden or dot-named file anywhere. A file that is there is read, or the run stops.
            var hasFile = !noPathGiven && File.Exists(settingsPath);
            if (hasFile)
                builder.AddJsonFile(new PhysicalFileProvider(Path.GetDirectoryName(settingsPath)!, ExclusionFilters.None),
                    Path.GetFileName(settingsPath), optional: false, reloadOnChange: false);
            builder
#if DEBUG
                .AddUserSecrets(Assembly.GetCallingAssembly(), optional: true)
#endif
                .AddEnvironmentVariables("SmithySettings_")
                .AddInMemoryCollection(CommandLineParser.ConfigOverrides);

            config = builder.Build();
            if (missingFile != null) MissingSettingsFiles.AddOrUpdate(config, missingFile);
            if (!hasFile) WithoutSettingsFile.AddOrUpdate(config, config);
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
