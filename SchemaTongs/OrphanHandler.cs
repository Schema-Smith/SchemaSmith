// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using log4net;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs;

public class OrphanHandler
{
    private readonly ILog _log = LogFactory.GetLogger("ProgressLog");

    /// <returns>How many files were kept because their object was not shown to be gone.</returns>
    public int ProcessOrphans(
        Dictionary<string, ExtractionFileIndex> folderIndexes,
        Platform platform,
        OrphanHandlingMode mode,
        HashSet<string> fullyExtractedFolders,
        string logsDirectory,
        Dictionary<string, ScriptObjectType> folderObjectTypes,
        IOrphanAbsenceProbe absenceProbe = null,
        string sourceWithoutObjects = null,
        string sourceSchema = null)
    {
        var keptUnproven = 0;
        var allOrphans = new Dictionary<string, List<string>>();

        foreach (var (folderName, index) in folderIndexes)
        {
            if (!fullyExtractedFolders.Contains(folderName)) continue;

            var orphans = index.GetOrphans();
            if (index.RetainedAttempted.Count > 0)
                _log.Warn($"  Retained {index.RetainedAttempted.Count} file(s) in {folderName} for objects this run could not extract; they are still in the database and are not treated as removed: "
                          + string.Join(", ", index.RetainedAttempted.Select(Path.GetFileName)));

            // A gated table absent from this source is the ShouldApplyExpression's doing,
            // not a removal — its declaration file is not an orphan.
            if (folderName == "Tables")
            {
                var gatedCount = orphans.Count(path => IsGatedTableFile(path, platform));
                orphans = orphans.Where(path => !IsGatedTableFile(path, platform)).ToList();
                if (gatedCount > 0)
                    _log.Info($"  Retained {gatedCount} gated table declaration file(s) (ShouldApplyExpression gated them off this source; not treated as orphans)");
            }

            // Extraction never reads SchemaSmith's own namespace, so a file there was never going to be marked
            // written. Those files are user-authored (the recycle-bin hooks live there), and a cleanup script
            // would drop them from the database.
            var excludedCount = orphans.Count(path => IsInExcludedNamespace(path, platform));
            if (excludedCount > 0)
            {
                orphans = orphans.Where(path => !IsInExcludedNamespace(path, platform)).ToList();
                _log.Info($"  Retained {excludedCount} file(s) in {folderName} for objects in the SchemaSmith namespace, which extraction does not read (not treated as orphans)");
            }

            // A script beside the declared form this run wrote for the same object (X.sql next to X.json) is superseded,
            // not orphaned: the object is still declared. It is deleted with the orphans, but never dropped.
            var superseded = orphans.Where(path => path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                                                && index.WasWritten(Path.ChangeExtension(path, ".json"))).ToList();
            if (superseded.Count > 0)
            {
                orphans = orphans.Except(superseded).ToList();
                foreach (var path in superseded)
                    _log.Info($"  {Path.GetFileName(path)} in {folderName} is superseded by the declared form ({Path.GetFileNameWithoutExtension(path)}.json); delete it");
                if (mode == OrphanHandlingMode.DetectDeleteAndCleanup)
                    foreach (var path in superseded)
                        FileWrapper.GetFromFactory().Delete(path);
            }

            // Not written this run is not the same as gone: only an object shown to be gone has an orphaned file.
            if (absenceProbe != null)
            {
                foreach (var path in orphans.ToList())
                {
                    var proof = Prove(absenceProbe, folderName, path, index);
                    if (proof.Proven) continue;
                    orphans.Remove(path);
                    keptUnproven++;
                    _log.Warn(proof.ShownPresent
                        ? $"  Kept {Path.GetFileName(path)} in {folderName}: its object is still in the database, but this account cannot see its definition, so it was not extracted. "
                          + "Give the account visibility of it (VIEW DEFINITION on SQL Server) and extract again."
                        : $"  Kept {Path.GetFileName(path)} in {folderName}: its object is in the package, and this account could not confirm whether it is still in the database ({proof.Reason}). "
                          + "Give the account visibility of it and extract again, or remove the file by hand if the object is gone.");
                }
            }

            if (orphans.Count > 0)
                allOrphans[folderName] = orphans;
        }

        if (allOrphans.Count == 0) return keptUnproven;

        LogOrphans(allOrphans);

        // A source that holds nothing is far more often the wrong one than a database whose every object was dropped.
        if (sourceWithoutObjects != null)
        {
            var files = allOrphans.Values.Sum(l => l.Count);
            _log.Warn($"  This extraction found no object in {sourceWithoutObjects}, while the package holds {files} file(s) for objects of these kinds. "
                      + (mode == OrphanHandlingMode.Detect ? "" : "Every file is kept, and no DROP is written. ")
                      + "Check that the source is the one meant; if its objects really are gone, remove the files by hand.");
            if (mode != OrphanHandlingMode.Detect) return keptUnproven + files;
        }

        if (mode == OrphanHandlingMode.Detect) return keptUnproven;

        ArchiveExistingCleanupScripts(logsDirectory);
        GenerateCleanupScripts(allOrphans, folderIndexes, platform, logsDirectory, folderObjectTypes, sourceSchema);

        if (mode == OrphanHandlingMode.DetectDeleteAndCleanup)
            DeleteOrphanFiles(allOrphans);
        return keptUnproven;
    }

    // A table's file declares its name; any other file is looked up by its own, and a numbered one also as its object is named.
    private static AbsenceProof Prove(IOrphanAbsenceProbe probe, string folderName, string path, ExtractionFileIndex index)
    {
        var proof = probe.Prove(folderName, path);
        var named = index.NamedAsItsObject(path);
        return proof.Proven && named != path && folderName != "Tables" ? probe.Prove(folderName, named) : proof;
    }

    private void LogOrphans(Dictionary<string, List<string>> allOrphans)
    {
        var totalCount = allOrphans.Values.Sum(l => l.Count);
        _log.Warn($"{totalCount} orphaned file(s) detected across {allOrphans.Count} folder(s):");

        foreach (var (folderName, orphans) in allOrphans)
        {
            _log.Warn($"  {folderName}: {orphans.Count} orphan(s)");
            foreach (var orphan in orphans)
                _log.Warn($"    {Path.GetFileName(orphan)}");
        }
    }

    private void ArchiveExistingCleanupScripts(string logsDirectory)
    {
        var directory = DirectoryWrapper.GetFromFactory();
        var file = FileWrapper.GetFromFactory();

        if (!directory.Exists(logsDirectory)) return;

        var existingScripts = directory.GetFiles(logsDirectory, "_OrphanCleanup_*.sql", SearchOption.TopDirectoryOnly);
        if (existingScripts.Length == 0) return;

        var archiveDir = Path.Join(logsDirectory, DateTime.Now.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture));
        directory.CreateDirectory(archiveDir);

        foreach (var script in existingScripts)
        {
            var destPath = Path.Combine(archiveDir, Path.GetFileName(script));
            file.Move(script, destPath);
        }
    }

    private void GenerateCleanupScripts(
        Dictionary<string, List<string>> allOrphans,
        Dictionary<string, ExtractionFileIndex> folderIndexes,
        Platform platform,
        string logsDirectory,
        Dictionary<string, ScriptObjectType> folderObjectTypes,
        string sourceSchema)
    {
        var file = FileWrapper.GetFromFactory();
        var directory = DirectoryWrapper.GetFromFactory();

        foreach (var (folderName, orphans) in allOrphans)
        {
            var objectType = folderObjectTypes.GetValueOrDefault(folderName, ScriptObjectType.None);
            var fileNames = orphans.Select(path => Path.GetFileName(folderIndexes[folderName].NamedAsItsObject(path))).ToList();

            var script = CleanupScriptGenerator.GenerateCleanupScript(fileNames, objectType, platform, folderName, sourceSchema);
            if (script == null) continue;

            directory.CreateDirectory(logsDirectory);
            var scriptFileName = $"_OrphanCleanup_{folderName.Replace(" ", "")}.sql";
            var scriptPath = Path.Combine(logsDirectory, scriptFileName);
            file.WriteAllText(scriptPath, script);

            var dropCount = fileNames.Count(f =>
                CleanupScriptGenerator.GenerateDropStatement(f, objectType, platform, folderName, sourceSchema) != null);
            _log.Info($"Generated {scriptFileName} with {dropCount} DROP statement(s).");
        }
    }

    internal static bool IsInExcludedNamespace(string path, Platform platform)
    {
        var prefix = platform.GetBasePlatform() == Platform.MySQL ? "SchemaSmith_" : "SchemaSmith.";
        // PostgreSQL's schemasmith is a user's schema, which extraction reads.
        return Path.GetFileName(path).StartsWith(prefix, platform == Platform.PostgreSQL ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGatedTableFile(string path, Platform platform)
    {
        try
        {
            var table = JsonHelper.TableLoad(path, platform);
            return !string.IsNullOrWhiteSpace(table?.ShouldApplyExpression);
        }
        catch
        {
            return false; // unreadable file: treat as a normal orphan
        }
    }

    private void DeleteOrphanFiles(Dictionary<string, List<string>> allOrphans)
    {
        var file = FileWrapper.GetFromFactory();
        foreach (var orphans in allOrphans.Values)
        {
            foreach (var orphan in orphans)
                file.Delete(orphan);
        }
    }
}
