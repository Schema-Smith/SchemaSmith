// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using Schema.Checkpointing;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// A deploy that names no checkpoint folder writes to the machine's, where a file outlives the run and a later
/// --ResumeQuench of a same-named target takes it up. Each suite run gets a folder of its own instead, removed at its end.
/// </summary>
public static class SuiteCheckpointFolder
{
    public static string Root => Path.Join(Path.GetTempPath(), "schemasmith-test-checkpoints");

    public static string Begin(string suite)
    {
        RemoveFoldersOfKilledRuns();
        var folder = Path.Join(Root, $"{suite}-{Environment.ProcessId}-{Guid.NewGuid().ToString()[..8]}");
        FileCheckpointManager.DefaultDirectoryOverride = folder;
        return folder;
    }

    public static void End()
    {
        var folder = FileCheckpointManager.DefaultDirectoryOverride;
        FileCheckpointManager.DefaultDirectoryOverride = null;
        if (folder != null && Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    // A killed run never reaches End. Two days is longer than any suite runs, so a folder that old is no live run's.
    private static void RemoveFoldersOfKilledRuns()
    {
        if (!Directory.Exists(Root)) return;
        foreach (var stale in Directory.GetDirectories(Root).Where(d => Directory.GetLastWriteTimeUtc(d) < DateTime.UtcNow.AddDays(-2)))
        {
            try { Directory.Delete(stale, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
