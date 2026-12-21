// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Schema.Configuration;
using Schema.Isolators;

namespace Schema.Utility;

public static class LogBackup
{
    // unloggedWarnings: warnings the run reports without logging them at Warn -- --Validate's board prints its findings
    // as plain lines, so its Warning findings would otherwise never count.
    public static void BackupLogsAndExit(string appName, int exitCode = 0, int unloggedWarnings = 0)
    {
        var promoted = EffectiveExitCode(exitCode, unloggedWarnings);
        if (promoted != exitCode)
        {
            exitCode = promoted;
            // Otherwise the run ends with its success line and exits 1, and nothing says why or which lines they were.
            var progressLog = LogFactory.GetLogger("ProgressLog");
            progressLog?.Info($"Exit code 1: {WarningCounter.Count + unloggedWarnings} warning(s) and ExitNonZeroOnWarning is on.");
            foreach (var warning in WarningCounter.Kept)
                progressLog?.Info($"  {warning}");
            if (WarningCounter.Count > WarningCounter.KeptWarnings)
                progressLog?.Info($"  ... and {WarningCounter.Count - WarningCounter.KeptWarnings} more; search the log for WARNING: and ERROR:.");
        }
        var backupDir = "UNKNOWN";
        try
        {
            var directory = DirectoryWrapper.GetFromFactory();
            var file = FileWrapper.GetFromFactory();
            var ext = 0;

            var cwd = ConfigHelper.ResolveLogPath();

            // Two runs from one install race here: CreateDirectory is idempotent, so both settle on the
            // same App.0001 and the loser's Copy hits a destination that already exists. That threw into
            // the catch below and exited 4 -- a run that had just printed PASS reported as a failure, which
            // CI parallelism makes routine. On a collision, take the next index and try again. A directory an
            // earlier run left behind is not a collision and does not use up an attempt: counting those meant that
            // once fifty backups existed, no run archived its logs again.
            const int maxCollisions = 50;
            const int maxIndex = 9999;
            var collisions = 0;
            var copied = false;
            while (!copied && collisions < maxCollisions && ext < maxIndex)
            {
                backupDir = Path.Join(cwd, $"{appName}.{$"{++ext}".PadLeft(4, '0')}");
                if (directory.Exists(backupDir)) continue;

                directory.CreateDirectory(backupDir);
                try
                {
                    // Only this run's logs: another run writing to the same folder at once has its own names.
                    foreach (var logFile in directory.GetFiles(cwd, $"{appName} - *.log", SearchOption.TopDirectoryOnly)
                                 .Where(f => IsThisRunsLog(Path.GetFileName(f))))
                        file.Copy(logFile, Path.Join(backupDir, ArchivedName(Path.GetFileName(logFile))));

                    // Deployment summary report (#243, E4e): archive the always-on Summary.json/.md
                    // alongside the run's logs. Harmless on tools that never write them (SchemaTongs,
                    // DataTongs) -- GetFiles simply matches nothing.
                    foreach (var summaryFile in directory.GetFiles(cwd, $"{appName} - Summary.*", SearchOption.TopDirectoryOnly))
                        file.Copy(summaryFile, Path.Join(backupDir, Path.GetFileName(summaryFile)));

                    copied = true;
                }
                catch (IOException)
                {
                    // Another run got here first. Leave its files alone and try the next directory.
                    collisions++;
                }
            }

            // Archiving logs is a convenience. Failing to do it must not overwrite the outcome the run
            // actually reached -- that is what turned a passing run into an exit-4 failure.
            if (!copied)
            {
                ConsoleOutput.Line();
                ConsoleOutput.Line($"UNABLE TO BACKUP LOG FILES TO {backupDir} -- the run's own result stands.");
            }

            EnvironmentWrapper.GetFromFactory().Exit(exitCode);
        }
        catch (Exception e)
        {
            ConsoleOutput.Line();
            ConsoleOutput.Line($"UNABLE TO BACKUP LOG FILES TO {backupDir}");
            ConsoleOutput.Line(e.ToString());
            // 4 says the work succeeded and only the archive failed; a run that did not succeed keeps its own code.
            EnvironmentWrapper.GetFromFactory().Exit(exitCode == 0 ? 4 : exitCode);
        }
    }

    // A suffixed name (".1234.log") is that run's; the usual name is the run's that took no suffix.
    private static bool IsThisRunsLog(string name) =>
        ConfigHelper.LogSuffix.Length > 0
            ? name.EndsWith(ConfigHelper.LogSuffix + ".log", StringComparison.Ordinal)
            : !Regex.IsMatch(name, @"\.\d+\.log$");

    // In the archive a run's logs take the usual names, so every archive reads the same.
    private static string ArchivedName(string name) =>
        ConfigHelper.LogSuffix.Length > 0 ? name[..^(ConfigHelper.LogSuffix.Length + 4)] + ".log" : name;

    /// <summary>
    /// Ends a run that failed for a reason the user can fix: the message on the console, the detail in the error log,
    /// and exit 2. An unhandled exception, by contrast, is a defect and exits 3.
    /// </summary>
    public static void FailedRunExit(string appName, RunFailedException e)
    {
        LogFactory.GetLogger("ProgressLog").Error(LevelPrefixConverter.ReleasedFailedLead + e.Message);
        LogFactory.GetLogger("ErrorLog").Error(e.Message, e);
        BackupLogsAndExit(appName, 2);
    }

    /// <summary>The code a run that would end with <paramref name="exitCode"/> exits with: 1 in place of 0 when it warned and
    /// ExitNonZeroOnWarning is on. The deployment summary records this, not the code before it.</summary>
    public static int EffectiveExitCode(int exitCode, int unloggedWarnings = 0) =>
        exitCode == 0 && WarningCounter.Count + unloggedWarnings > 0 && ExitNonZeroOnWarning() ? 1 : exitCode;

    // The command line wins over a settings file, so --ExitNonZeroOnWarning:false is off whatever the file says.
    private static bool ExitNonZeroOnWarning() =>
        CommandLineParser.ContainsSwitch(SettingsKeys.ExitNonZeroOnWarning)
            ? CommandLineParser.SwitchIsOn(SettingsKeys.ExitNonZeroOnWarning)
            : string.Equals(FactoryContainer.ResolveOrCreate<IConfigurationRoot>()[SettingsKeys.ExitNonZeroOnWarning], "true",
                StringComparison.OrdinalIgnoreCase);

    public static void UnhandledExceptionLogger(string appName, UnhandledExceptionEventArgs e)
    {
        // Not a defect: the account could not install the helpers. The message says what and why; the detail is in the error log.
        if (e.ExceptionObject is KindleRefusedException refused)
        {
            LogFactory.GetLogger("ProgressLog").Error(refused.Message);
            LogFactory.GetLogger("ErrorLog").Error(refused.Message, refused);
            BackupLogsAndExit(appName, 3);
            return;
        }
        LogFactory.GetLogger("ProgressLog").Error($"Unexpected failure - see the error log:\r\n{e.ExceptionObject}");
        LogFactory.GetLogger("ErrorLog").Error(e.ExceptionObject);

        BackupLogsAndExit(appName, 3);
    }
}
