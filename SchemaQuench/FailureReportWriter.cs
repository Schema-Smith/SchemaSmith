// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SchemaQuench;

/// <summary>
/// Pure rendering of collected <see cref="FailureRecord"/>s into the end-of-run roll-up block
/// (a one-line phase-grouped header summary followed by a per-failure entry). No I/O — the caller
/// routes the returned string to the FailureLog logger and the console. Empty string ⇒ no failures.
/// </summary>
public static class FailureReportWriter
{
    public static string Render(IReadOnlyCollection<FailureRecord> records)
    {
        if (records.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        var byPhase = records.GroupBy(r => r.Phase).ToList();
        var summary = string.Join(", ", byPhase.Select(g => $"{g.Count()} {g.Key}"));
        sb.AppendLine(CultureInfo.InvariantCulture, $"{records.Count} failure(s): {summary}");
        sb.AppendLine();

        foreach (var record in records)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"─── FAILED  [{record.Phase}]  {record.ScopeKey} ───");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Error: {record.Error}");
            // A deploy refused for another deploy's lock ran no SQL, so there is nothing to write.
            if (record.Kind != "deployLocked")
                sb.AppendLine(CultureInfo.InvariantCulture, $"Debug SQL: {record.ArtifactPath ?? (DebugSql.Enabled ? "n/a" : "rerun with --WriteDebugSql to write it")}");
            // The Debug SQL line already says how to get the file; the log's own copy of that hint is left out of the context.
            var context = record.ContextTail.Where(line => !line.Contains(DebugSql.HowToGetItLead, StringComparison.Ordinal)).ToList();
            if (context.Count == 0)
                sb.AppendLine("Context: none captured");
            else
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"Context (last {context.Count} lines):");
                foreach (var line in context) sb.AppendLine(CultureInfo.InvariantCulture, $"  {line}");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
