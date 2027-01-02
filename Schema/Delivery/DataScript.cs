// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// What a deploy does to a script of the package before and after it sends the script's batches: a merge script DataTongs wrote
/// on one server, or in an earlier release, needs changes on another. Public so an in-process caller that sends the batches
/// itself delivers the same rows as SchemaQuench, which calls this too. For each run of a script: <see cref="Check"/> once,
/// <see cref="BatchFor"/> for each batch just before it is sent, and <see cref="EndFailed"/> when one fails or skips the rest.
/// </summary>
public static class DataScript
{
    /// <summary>
    /// Refuses a script that would store wrong values or cannot be read, before its first statement. Call it for any script: the
    /// text of a procedure, view or other module it creates does not run with it, and is not judged.
    /// </summary>
    /// <returns>What to warn of, one text each, for a script that may run; empty when there is nothing.</returns>
    /// <param name="command">A command on the target, in the target database. Its text and parameters are replaced.</param>
    /// <param name="platform">The target's platform.</param>
    /// <param name="scriptPath">Names the script in a refusal; the file is not read. Null or empty for a script without one.</param>
    /// <param name="batches">The script's batches, with their tokens replaced.</param>
    /// <param name="preview">True when the script is listed and not run: data that still holds a query token is then not judged.</param>
    /// <param name="queryTokens">The names of the tokens a query gives their value in a deploy; null when they are not known, and then any token counts as one.</param>
    /// <exception cref="DataException">The script's data is not a list of rows, holds a value that cannot be written or that this server misreads, or has a key that differs from its column only in case.</exception>
    /// <exception cref="InvalidOperationException">The script calls JSON_TABLE on a MySQL patch whose JSON_TABLE stores large integers wrongly, or DataTongs wrote it and the MySQL server is older than 8.0, or an earlier release wrote it to turn a PostgreSQL table's rules off in a way that cannot deliver on this server.</exception>
    public static IReadOnlyList<string> Check(IDbCommand command, Platform platform, string scriptPath, IReadOnlyList<string> batches, bool preview = false,
        Func<string, string, Table> declaredTable = null, IReadOnlyCollection<string> queryTokens = null)
    {
        batches = [.. batches.Select(b => ModuleScriptIdentity.StatementsThatRun(b, platform))];
        var name = string.IsNullOrWhiteSpace(scriptPath) ? GeneratedScriptContent.UnnamedScript : System.IO.Path.GetFileName(scriptPath);
        string misreading = null;
        if (platform.GetBasePlatform() == Platform.MySQL && batches.Any(b => b.Contains("JSON_TABLE", StringComparison.OrdinalIgnoreCase) || b.Contains("@json_data", StringComparison.Ordinal)))
        {
            var version = MergeScriptHelper.ServerVersionMySql(command);
            if (MergeScriptHelper.TooOldForScriptMySql(version, name, batches) is { } tooOld) throw new InvalidOperationException(tooOld);
            if (MergeScriptHelper.UnmarkedJsonTableRefusalMySql(version, name, batches) is { } refusal) throw new InvalidOperationException(refusal);
            if (MergeScriptHelper.JsonTableMisreadsScalarsMySql(version) && !batches.Any(b => b.Contains(MergeScriptHelper.TypedRowSourceOpenMySql, StringComparison.Ordinal)))
                misreading = version;
        }
        var emptied = GeneratedScriptContent.RefuseUndeliverable(platform, name, batches, preview, misreading, command, declaredTable, queryTokens);
        if (preview) emptied = [.. emptied, .. WarnOfTwoRowsOfOneKey(command, platform, name, batches, queryTokens)];
        if (platform.GetBasePlatform() != Platform.PostgreSQL) return emptied;
        var (cannotDeliver, warning) = MergeScriptHelper.OlderSwitchesPostgreSql(command, name, batches);
        if (cannotDeliver != null) throw new InvalidOperationException(cannotDeliver);
        return warning == null ? emptied : [.. emptied, warning];
    }

    // The stored rows decide it, and a script of the package may change them first: a preview warns, and the deploy refuses.
    private static List<string> WarnOfTwoRowsOfOneKey(IDbCommand command, Platform platform, string name, IReadOnlyList<string> batches,
        IReadOnlyCollection<string> queryTokens)
    {
        var warnings = new List<string>();
        foreach (var batch in batches.Where(b => GeneratedScriptContent.FillsATableThatIsThere(platform, command, b, queryTokens)))
        {
            string refused;
            try
            {
                refused = MergeScriptHelper.TwoRowsOfOneKey(platform, command, BatchFor(command, platform, batch));
            }
            catch (System.Data.Common.DbException ex)
            {
                if (GeneratedScriptContent.RepeatsAKey(platform, batch))
                    warnings.Add($"The data of {name} has two rows with one key, and they cannot be compared with the table as it is now ({ex.Message}). The deploy checks them.");
                continue;
            }
            if (refused != null) warnings.Add(MergeScriptHelper.TheDeployWouldFail(refused));
        }
        return warnings;
    }

    /// <summary>The text to send for one batch. Call it just before sending: it can read the columns of the table the batch fills.</summary>
    /// <param name="command">A command on the target, in the target database. Its text and parameters can be replaced.</param>
    /// <param name="platform">The target's platform.</param>
    /// <param name="batch">The batch, with its tokens replaced.</param>
    public static string BatchFor(IDbCommand command, Platform platform, string batch) =>
        platform.GetBasePlatform() != Platform.MySQL ? GeneratedScriptContent.WithoutUtc(command, platform, batch)
            : MergeScriptHelper.RewriteTypedRowSourcesForTargetMySql(command,
                MergeScriptHelper.IgnorePrefixIndexesForTargetMySql(command, MergeScriptHelper.ReplaceOneStepRowSequenceMySql(GeneratedScriptContent.WithoutUtc(command, platform, batch))));

    /// <summary>
    /// Ends what a script that stopped part-way left open in its session: the transaction, whose rows are rolled back, and the time zone. Throws
    /// nothing when the connection is gone, so the script's own error is the one to report.
    /// </summary>
    /// <param name="command">The command the batches were sent with.</param>
    /// <param name="platform">The target's platform.</param>
    /// <param name="batches">The script's batches.</param>
    public static void EndFailed(IDbCommand command, Platform platform, IReadOnlyCollection<string> batches)
    {
        if (command.Connection is not { State: not ConnectionState.Open }) GeneratedScriptContent.EndFailedMerge(command, platform, batches);
    }

    /// <summary>The error to report for a script that failed: a refusal in words, where MySQL and MariaDB can only report a number that does not convert, and for two rows with one key what to do about them.</summary>
    /// <param name="error">What the server or the driver threw.</param>
    /// <param name="platform">The target's platform.</param>
    /// <param name="batches">The script's batches.</param>
    public static Exception ErrorOf(Exception error, Platform platform, IReadOnlyCollection<string> batches)
    {
        var told = MergeScriptHelper.InOwnWords(error, platform, batches);
        return told is System.Data.Common.DbException or InvalidOperationException && told.Message.Contains(MergeScriptHelper.TwoRows, StringComparison.OrdinalIgnoreCase)
            ? new InvalidOperationException($"{told.Message.TrimEnd().TrimEnd('.')}.{MergeScriptHelper.TellThemApart}", error)
            : told;
    }
}
