// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Checkpointing;

internal class DatabaseCheckpoint
{
    public string ProductName { get; set; } = "";
    public string TemplateName { get; set; } = "";
    public string Server { get; set; } = "";
    public string Port { get; set; }
    public string DatabaseName { get; set; } = "";
    public string SchemaName { get; set; } = "";
    // UTC, as the deployment summary reports times.
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public Guid? RunId { get; set; }

    public List<string> CompletedSteps { get; set; } = [];
    public Dictionary<DatabaseScriptSlot, List<string>> CompletedScripts { get; set; } = new();

    public void AddStep(string stepName)
    {
        if (!CompletedSteps.Any(s => s.Equals(stepName, StringComparison.OrdinalIgnoreCase)))
            CompletedSteps.Add(stepName);
    }

    public bool RemoveStep(string stepName) => CompletedSteps.RemoveAll(s => s.Equals(stepName, StringComparison.OrdinalIgnoreCase)) > 0;

    public bool HasCompletedStep(string stepName)
    {
        return CompletedSteps.Any(s => s.Equals(stepName, StringComparison.OrdinalIgnoreCase));
    }

    public void AddCompletedScript(DatabaseScriptSlot slot, string scriptPath)
    {
        if (!CompletedScripts.ContainsKey(slot)) CompletedScripts[slot] = new List<string>();
        var normalizedPath = NormalizePath(scriptPath);
        if (!CompletedScripts[slot].Contains(normalizedPath, StringComparer.Ordinal))
            CompletedScripts[slot].Add(normalizedPath);
    }

    public bool RemoveCompletedScript(DatabaseScriptSlot slot, string scriptPath) =>
        CompletedScripts.TryGetValue(slot, out var scripts) && scripts.Remove(NormalizePath(scriptPath));

    public bool HasCompletedScript(DatabaseScriptSlot slot, string scriptPath)
    {
        if (!CompletedScripts.TryGetValue(slot, out var scripts)) return false;
        var normalizedPath = NormalizePath(scriptPath);
        return scripts.Contains(normalizedPath, StringComparer.Ordinal)
               || (scripts.Contains(normalizedPath, StringComparer.OrdinalIgnoreCase) && CaseIsOnlySpelling(scriptPath));
    }

    // Where the folder ignores case, another spelling is the same file. A zip holds two such entries on any disk.
    private static bool CaseIsOnlySpelling(string scriptPath) =>
        ProductDirectoryWrapper.GetFromFactory() is not ZipDirectoryWrapper && FileSystemCase.IsIgnoredIn(Path.GetDirectoryName(scriptPath));

    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/');
    }
}
