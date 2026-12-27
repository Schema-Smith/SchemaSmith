// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;

namespace SchemaQuench;

/// <summary>
/// Classifies an object script's type from its folder placement (#243 E5) — never from the SQL
/// body. Object folders are user-organized by convention (Procedures / Views / Functions); an
/// unrecognized folder yields the generic "objectScript". The report's scriptsRan total does not
/// depend on this classification — only the per-object Details label does.
/// </summary>
public static class ObjectScriptClassifier
{
    public static string Classify(string logPath)
    {
        var folders = (logPath ?? "").Split('/', '\\').Select(seg => seg.Trim().ToLowerInvariant()).ToList();
        // Only the folders inside the template: one above the package, or the template's own name, says nothing of the script.
        foreach (var s in folders.Skip(folders.LastIndexOf("templates") is var at and >= 0 ? at + 2 : 0))
        {
            if (s is "procedures" or "storedprocedures" or "procs") return "procedure";
            if (s is "views") return "view";
            if (s is "functions" or "funcs") return "function";
        }

        return "objectScript";
    }
}
