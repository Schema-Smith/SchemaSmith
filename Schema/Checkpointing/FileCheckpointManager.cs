// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Checkpointing;

/// <summary>
/// ICheckpointing implementation that tracks completed steps and scripts to disk,
/// enabling SchemaQuench to resume interrupted deployments. Uses INI-style checkpoint
/// files with thread-safe writes.
/// </summary>
public class FileCheckpointManager : ICheckpointing
{
    private readonly string _checkpointDirectory;
    // Whether this run takes up progress files already on disk. Only --ResumeQuench should: the folder is shared by
    // every run for the same user, and the file names do not identify the run, so a run that is not resuming would
    // otherwise read a concurrent run's progress as its own and skip steps it never ran.
    private readonly bool _adoptExisting;
    private readonly ConcurrentDictionary<string, DatabaseCheckpoint> _dbCheckpoints = new();
    private static readonly ConcurrentDictionary<string, object> FileLocks = new();
    private const string RunIdLine = "# RunId:";
    private Guid? _runId;

    public void StampRunId(Guid runId) => _runId = runId;

    public Guid? ResumedRunId { get; private set; }

    public FileCheckpointManager() : this(DefaultDirectory) { }

    public FileCheckpointManager(string checkpointDirectory)
        : this(checkpointDirectory, CommandLineParser.ContainsSwitch("ResumeQuench")) { }

    public FileCheckpointManager(string checkpointDirectory, bool adoptExisting)
    {
        _adoptExisting = adoptExisting;
        _checkpointDirectory = checkpointDirectory ?? throw new ArgumentNullException(nameof(checkpointDirectory));
        if (!DirectoryWrapper.GetFromFactory().Exists(_checkpointDirectory))
            DirectoryWrapper.GetFromFactory().CreateDirectory(_checkpointDirectory);
    }

    public static ICheckpointing GetFromFactory()
        => FactoryContainer.ResolveOrCreate<ICheckpointing, FileCheckpointManager>();

    /// <summary>Set by the integration suites for their run, so their deploys never write to the machine's folder.</summary>
    internal static string DefaultDirectoryOverride { get; set; }

    internal static string DefaultDirectory
        => DefaultDirectoryOverride ?? Path.Join(Path.GetTempPath(), "schemaquench-checkpoints");

    public void Track(TrackingScope scope, string stepName, Action work)
    {
        if (IsDatabaseScope(scope))
        {
            var checkpoint = GetOrLoadDatabaseCheckpoint(scope);
            if (checkpoint.HasCompletedStep(stepName)) return;

            work();

            checkpoint.AddStep(stepName);
            SaveDatabaseCheckpoint(checkpoint);
        }
        else
            throw new ArgumentException("Checkpoints are kept per database: the scope names no database.", nameof(scope));
    }

    public bool ResumedAny { get; private set; }

    // A plain run discards only its own targets' checkpoints, as it reaches each one; a failed deploy of the same
    // product to another database keeps its resume point.
    public void DeleteCheckpointsOfThisRun(string productName)
    {
        foreach (var checkpoint in _dbCheckpoints.Where(kv => kv.Key.StartsWith(productName + "|", StringComparison.Ordinal)).Select(kv => kv.Value).ToList())
        {
            var filePath = GetDatabaseCheckpointPath(checkpoint.ProductName, checkpoint.TemplateName, ServerSegment(checkpoint.Server, checkpoint.Port), checkpoint.DatabaseName, checkpoint.SchemaName);
            try { FileWrapper.GetFromFactory().Delete(filePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        foreach (var key in _dbCheckpoints.Keys.Where(k => k.StartsWith(productName + "|", StringComparison.Ordinal)).ToList())
            _dbCheckpoints.TryRemove(key, out _);
        DeleteProductCheckpoint(productName);
    }

    /// <summary>Clean up checkpoint files after a successful deployment.</summary>
    public void DeleteCheckpoints(string productName)
    {
        DeleteProductCheckpoint(productName);
        DeleteDatabaseCheckpoints(productName);
        var keysToRemove = _dbCheckpoints.Keys.Where(k => k.StartsWith(productName + "|", StringComparison.Ordinal)).ToList();
        foreach (var key in keysToRemove)
            _dbCheckpoints.TryRemove(key, out _);
    }

    public bool HasCompleted(TrackingScope scope, string stepName)
    {
        if (IsDatabaseScope(scope))
            return GetOrLoadDatabaseCheckpoint(scope).HasCompletedStep(stepName);
        throw new ArgumentException("Checkpoints are kept per database: the scope names no database.", nameof(scope));
    }

    public bool HasCompletedScript(TrackingScope scope, string slot, string scriptPath)
    {
        if (IsDatabaseScope(scope))
        {
            if (!Enum.TryParse<DatabaseScriptSlot>(slot, true, out var scriptSlot)) return false;
            return GetOrLoadDatabaseCheckpoint(scope).HasCompletedScript(scriptSlot, scriptPath);
        }

        throw new ArgumentException("Checkpoints are kept per database: the scope names no database.", nameof(scope));
    }

    public void MarkStepCompleted(TrackingScope scope, string stepName)
    {
        if (IsDatabaseScope(scope))
        {
            var checkpoint = GetOrLoadDatabaseCheckpoint(scope);
            checkpoint.AddStep(stepName);
            SaveDatabaseCheckpoint(checkpoint);
        }
        else
            throw new ArgumentException("Checkpoints are kept per database: the scope names no database.", nameof(scope));
    }

    public void ForgetStep(TrackingScope scope, string stepName)
    {
        if (!IsDatabaseScope(scope)) throw new ArgumentException("Checkpoints are kept per database: the scope names no database.", nameof(scope));
        var checkpoint = GetOrLoadDatabaseCheckpoint(scope);
        if (checkpoint.RemoveStep(stepName)) SaveDatabaseCheckpoint(checkpoint);
    }

    public void MarkScriptCompleted(TrackingScope scope, string slot, string scriptPath)
    {
        if (IsDatabaseScope(scope))
        {
            if (!Enum.TryParse<DatabaseScriptSlot>(slot, true, out var scriptSlot)) return;
            var checkpoint = GetOrLoadDatabaseCheckpoint(scope);
            checkpoint.AddCompletedScript(scriptSlot, scriptPath);
            SaveDatabaseCheckpoint(checkpoint);
        }
        else
            throw new ArgumentException("Checkpoints are kept per database: the scope names no database.", nameof(scope));
    }

    public void ForgetScript(TrackingScope scope, string slot, string scriptPath)
    {
        if (!IsDatabaseScope(scope)) throw new ArgumentException("Checkpoints are kept per database: the scope names no database.", nameof(scope));
        if (!Enum.TryParse<DatabaseScriptSlot>(slot, true, out var scriptSlot)) return;
        var checkpoint = GetOrLoadDatabaseCheckpoint(scope);
        if (checkpoint.RemoveCompletedScript(scriptSlot, scriptPath)) SaveDatabaseCheckpoint(checkpoint);
    }

    public DatabaseCheckpointSummary GetDatabaseCheckpointSummary(TrackingScope scope)
    {
        if (!IsDatabaseScope(scope)) return DatabaseCheckpointSummary.Empty;

        var filePath = GetDatabaseCheckpointPath(scope.ProductName, scope.TemplateName, ServerSegment(scope.Server, scope.Port), scope.DatabaseName, scope.SchemaName);
        if (!FileWrapper.GetFromFactory().Exists(filePath) && FileAnEarlierReleaseNamed(scope) == null) return DatabaseCheckpointSummary.Empty;

        var checkpoint = GetOrLoadDatabaseCheckpoint(scope);
        return new DatabaseCheckpointSummary(
            CompletedSteps: checkpoint.CompletedSteps.Count,
            TotalCompletedScripts: checkpoint.CompletedScripts.Values.Sum(s => s.Count));
    }

    // A template need not be named, so a database scope is known by its database.
    private static bool IsDatabaseScope(TrackingScope scope) =>
        !string.IsNullOrEmpty(scope.DatabaseName);

    #region Database Checkpoint I/O

    // A file carrying this line was written by a run that stopped before it finished: a run that finishes removes its files,
    // and a preview records nothing. Earlier formats were left by finished runs (2026.12.0) or by previews (2.8 and earlier).
    public const string CurrentFormatLine = "# Format: 3";

    private DatabaseCheckpoint GetOrLoadDatabaseCheckpoint(TrackingScope scope)
    {
        // CompositeKey includes SchemaName so two iterations of the same template against
        // the same DB but for different tenant schemas don't collide.
        return _dbCheckpoints.GetOrAdd(scope.CompositeKey, _ => LoadDatabaseCheckpoint(scope));
    }

    private DatabaseCheckpoint LoadDatabaseCheckpoint(TrackingScope scope)
    {
        var filePath = GetDatabaseCheckpointPath(scope.ProductName, scope.TemplateName, ServerSegment(scope.Server, scope.Port), scope.DatabaseName, scope.SchemaName);
        if (FileAnEarlierReleaseNamed(scope) is { } earlier) SetAsideEarlierFile(scope, earlier);
        var exists = FileWrapper.GetFromFactory().Exists(filePath);
        // A run that is not resuming starts this target fresh, so a resume after it fails cannot take up an older run's steps.
        if (exists && !_adoptExisting)
        {
            try { FileWrapper.GetFromFactory().Delete(filePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        string content = null;
        if (exists && _adoptExisting)
        {
            try { content = FileWrapper.GetFromFactory().ReadAllText(filePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (content == null) exists = false;
            else if (!content.Contains(CurrentFormatLine))
            {
                SetAsideEarlierFile(scope, filePath);
                exists = false;
            }
        }
        if (exists && _adoptExisting) ResumedAny = true;
        if (!_adoptExisting || !exists)
            return new DatabaseCheckpoint
            {
                ProductName = scope.ProductName,
                TemplateName = scope.TemplateName,
                Server = scope.Server,
                Port = scope.Port,
                DatabaseName = scope.DatabaseName,
                SchemaName = scope.SchemaName ?? ""
            };

        try
        {
            var checkpoint = ParseDatabaseCheckpoint(content, scope.ProductName, scope.TemplateName, scope.Server, scope.DatabaseName, scope.SchemaName);
            checkpoint.Port = scope.Port;
            ResumedRunId ??= checkpoint.RunId;
            return checkpoint;
        }
        catch
        {
            return new DatabaseCheckpoint
            {
                ProductName = scope.ProductName,
                TemplateName = scope.TemplateName,
                Server = scope.Server,
                Port = scope.Port,
                DatabaseName = scope.DatabaseName,
                SchemaName = scope.SchemaName ?? ""
            };
        }
    }

    private void SetAsideEarlierFile(TrackingScope scope, string filePath)
    {
        if (_adoptExisting)
            LogFactory.GetLogger("ProgressLog").Warn(
                $"[{scope.DatabaseName}] not resumed: {filePath} was written by an earlier SchemaQuench, which also left the file "
                + "of a run that finished, so this database is deployed in full.");
        try { FileWrapper.GetFromFactory().Delete(filePath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // TRANSITIONAL (checkpoint files named by 2026.12.0 and earlier, without the key at the end): such a file may be another
    // product's or database's on a disk that ignores case, so its own header says whose it is. Delete with the product-scope
    // checkpoints below (Community roadmap: TRANSITIONAL entries).
    private string FileAnEarlierReleaseNamed(TrackingScope scope)
    {
        var filePath = Path.Join(_checkpointDirectory,
            $"{ReadableName(scope.ProductName, scope.TemplateName, ServerSegment(scope.Server, scope.Port), scope.DatabaseName, scope.SchemaName)}.checkpoint");
        if (!FileWrapper.GetFromFactory().Exists(filePath)) return null;
        var header = HeaderLines(filePath);
        return header.Contains($"# Product: {scope.ProductName}") && header.Contains($"# Template: {scope.TemplateName}")
               && header.Contains($"# Database: {scope.DatabaseName}") && (string.IsNullOrEmpty(scope.SchemaName) || header.Contains($"# Schema: {scope.SchemaName}"))
            ? filePath
            : null;
    }

    private static HashSet<string> HeaderLines(string filePath)
    {
        try
        {
            return (FileWrapper.GetFromFactory().ReadAllText(filePath) ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .TakeWhile(l => l.StartsWith('#')).ToHashSet(StringComparer.Ordinal);
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private void SaveDatabaseCheckpoint(DatabaseCheckpoint checkpoint)
    {
        var filePath = GetDatabaseCheckpointPath(checkpoint.ProductName, checkpoint.TemplateName, ServerSegment(checkpoint.Server, checkpoint.Port), checkpoint.DatabaseName, checkpoint.SchemaName);
        checkpoint.RunId = _runId ?? checkpoint.RunId;
        WriteFileThreadSafe(filePath, FormatDatabaseCheckpoint(checkpoint));
    }

    private void DeleteDatabaseCheckpoints(string productName)
    {
        var pattern = $"{FileNameEncoder.Encode(productName)}.*.checkpoint";
        try
        {
            var files = DirectoryWrapper.GetFromFactory().GetFiles(_checkpointDirectory, pattern, SearchOption.TopDirectoryOnly);
            foreach (var file in files.Where(f => !f.EndsWith(".product.checkpoint", StringComparison.Ordinal) && HeaderLines(f).Contains($"# Product: {productName}")))
            {
                try { FileWrapper.GetFromFactory().Delete(file); }
                catch { }
            }
        }
        catch { }
    }

    public static string ServerSegment(string server, string port) => string.IsNullOrEmpty(port) ? server : $"{server},{port}";

    private string GetDatabaseCheckpointPath(string productName, string templateName, string server, string databaseName, string schemaName)
    {
        return Path.Join(_checkpointDirectory, DatabaseCheckpointFileName(productName, templateName, server, databaseName, schemaName));
    }

    /// <summary>The file one target's progress is kept in: its names, then a key made of them. The names alone do not tell two
    /// targets apart where the folder ignores case (<c>Shop</c> and <c>shop</c>) or where a name holds a dot. A server's name
    /// ignores case, so its spelling is no part of the key.</summary>
    public static string DatabaseCheckpointFileName(string productName, string templateName, string server, string databaseName, string schemaName)
    {
        // A name cannot hold '/' once encoded.
        var names = string.Join('/', new[] { productName, templateName, server?.ToLowerInvariant(), databaseName, schemaName }.Select(n => FileNameEncoder.Encode(n ?? "")));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(names)))[..8].ToLowerInvariant();
        return $"{ReadableName(productName, templateName, server, databaseName, schemaName)}.{key}.checkpoint";
    }

    private static string ReadableName(string productName, string templateName, string server, string databaseName, string schemaName) =>
        string.Join('.', new[] { productName, templateName, server, databaseName, schemaName }.Select(n => FileNameEncoder.Encode(n ?? "")));

    internal static DatabaseCheckpoint ParseDatabaseCheckpoint(string content, string productName, string templateName, string server, string databaseName, string schemaName = "")
    {
        var checkpoint = new DatabaseCheckpoint
        {
            ProductName = productName,
            TemplateName = templateName,
            Server = server,
            DatabaseName = databaseName,
            SchemaName = schemaName ?? ""
        };

        var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        string currentSection = null;

        foreach (var line in lines)
        {
            var trimmedLine = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmedLine)) continue;

            if (trimmedLine.StartsWith("# Started:", StringComparison.Ordinal))
            {
                var dateStr = trimmedLine.Substring("# Started:".Length).Trim();
                if (DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var startedAt))
                    checkpoint.StartedAt = startedAt;
                continue;
            }

            if (trimmedLine.StartsWith(RunIdLine, StringComparison.Ordinal))
            {
                if (Guid.TryParse(trimmedLine[RunIdLine.Length..].Trim(), out var runId)) checkpoint.RunId = runId;
                continue;
            }

            if (trimmedLine.StartsWith("#", StringComparison.Ordinal)) continue;

            if (trimmedLine.StartsWith("[", StringComparison.Ordinal) && trimmedLine.EndsWith("]", StringComparison.Ordinal))
            {
                currentSection = trimmedLine.Substring(1, trimmedLine.Length - 2);
                continue;
            }

            var slotMap = new Dictionary<string, DatabaseScriptSlot>(StringComparer.OrdinalIgnoreCase)
            {
                ["Completed Steps"] = (DatabaseScriptSlot)(-1),
                ["Setup Scripts"] = DatabaseScriptSlot.Setup,
                ["Before Scripts"] = DatabaseScriptSlot.Before,
                ["Object Scripts"] = DatabaseScriptSlot.Object,
                ["After Tables Object Scripts"] = DatabaseScriptSlot.AfterTablesObject,
                ["Between Tables And Keys Scripts"] = DatabaseScriptSlot.BetweenTablesAndKeys,
                ["After Table Scripts"] = DatabaseScriptSlot.AfterTable,
                ["Table Data Scripts"] = DatabaseScriptSlot.TableData,
                ["After Scripts"] = DatabaseScriptSlot.After
            };

            if (currentSection != null && slotMap.TryGetValue(currentSection, out var slot))
            {
                if ((int)slot == -1)
                    checkpoint.CompletedSteps.Add(trimmedLine);
                else
                    checkpoint.AddCompletedScript(slot, trimmedLine);
            }
        }

        return checkpoint;
    }

    internal static string FormatDatabaseCheckpoint(DatabaseCheckpoint checkpoint)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# SchemaQuench Database Checkpoint");
        sb.AppendLine(CurrentFormatLine);
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Product: {checkpoint.ProductName}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Template: {checkpoint.TemplateName}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Server: {checkpoint.Server}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Database: {checkpoint.DatabaseName}");
        if (!string.IsNullOrEmpty(checkpoint.SchemaName))
            sb.AppendLine(CultureInfo.InvariantCulture, $"# Schema: {checkpoint.SchemaName}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Started: {checkpoint.StartedAt:yyyy-MM-dd HH:mm:ss}Z");
        if (checkpoint.RunId != null) sb.AppendLine(CultureInfo.InvariantCulture, $"{RunIdLine} {checkpoint.RunId}");
        sb.AppendLine();

        sb.AppendLine("[Completed Steps]");
        foreach (var step in checkpoint.CompletedSteps) sb.AppendLine(step);
        sb.AppendLine();

        WriteSlotScripts(checkpoint, DatabaseScriptSlot.Setup, "Setup Scripts", sb);
        WriteSlotScripts(checkpoint, DatabaseScriptSlot.Before, "Before Scripts", sb);
        WriteSlotScripts(checkpoint, DatabaseScriptSlot.Object, "Object Scripts", sb);
        WriteSlotScripts(checkpoint, DatabaseScriptSlot.AfterTablesObject, "After Tables Object Scripts", sb);
        WriteSlotScripts(checkpoint, DatabaseScriptSlot.BetweenTablesAndKeys, "Between Tables And Keys Scripts", sb);
        WriteSlotScripts(checkpoint, DatabaseScriptSlot.AfterTable, "After Table Scripts", sb);
        WriteSlotScripts(checkpoint, DatabaseScriptSlot.TableData, "Table Data Scripts", sb);
        WriteSlotScripts(checkpoint, DatabaseScriptSlot.After, "After Scripts", sb);

        return sb.ToString();
    }

    private static void WriteSlotScripts(DatabaseCheckpoint checkpoint, DatabaseScriptSlot slot, string sectionName, StringBuilder sb)
    {
        sb.AppendLine(CultureInfo.InvariantCulture, $"[{sectionName}]");
        if (checkpoint.CompletedScripts.TryGetValue(slot, out var scripts))
            foreach (var script in scripts)
                sb.AppendLine(script);
        sb.AppendLine();
    }

    #endregion

    // TRANSITIONAL (product-scope checkpoints, written by 2.7 and earlier, read by none since 2.8): a run that succeeds still
    // deletes one a 2.7 run left behind, and the resume scan skips it. Delete both, and these two methods, in the release
    // two past 2026.12.0, when no 2.7 checkpoint can be left to clean up (Community roadmap: TRANSITIONAL entries).
    private void DeleteProductCheckpoint(string productName)
    {
        var filePath = GetProductCheckpointPath(productName);
        try { if (FileWrapper.GetFromFactory().Exists(filePath)) FileWrapper.GetFromFactory().Delete(filePath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string GetProductCheckpointPath(string productName) =>
        Path.Join(_checkpointDirectory, $"{FileNameEncoder.Encode(productName)}.product.checkpoint");

    private void WriteFileThreadSafe(string filePath, string content)
    {
        var lockObj = FileLocks.GetOrAdd(filePath, _ => new object());
        lock (lockObj)
        {
            FileWrapper.GetFromFactory().WriteAllText(filePath, content);
        }
    }
}
