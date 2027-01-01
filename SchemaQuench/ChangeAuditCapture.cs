// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Threading;

namespace SchemaQuench;

// Mode is the form a statement ran in under OnlineApply (online, resumable, unavailable); null for everything else.
// Target is where the change was made; a fleet run records the same change once per target.
// Detail and EstimatedRows describe a destructive change (H3): what changed, and the table's rows from the catalog.
// Reason says why an object script ran (ModuleRunReason); null for everything else.
public sealed record ChangeAuditRow(string ObjectType, string ObjectName, string Action, string Mode = null, ChangeTarget Target = null,
    string Detail = null, long? EstimatedRows = null, string Reason = null);

// Schema is set only for a schema template's iteration.
public sealed record ChangeTarget(string Server, string Database, string Schema = null);

/// <summary>
/// Run-level collector for object-change audit rows (#243 E5). The 4 table quench procs write rows
/// to a session-scoped ChangeAudit table; <see cref="ChangeAuditReader"/> drains them per work unit
/// into this capture. Object scripts (procs/views/functions) are recorded C#-side as Action "ran"
/// (idempotent re-apply — we cannot know they changed anything). <see cref="Instrumented"/> is set
/// true only once a real audit read has succeeded for the run's engine, so a run on an engine whose
/// procs do not yet emit stays honestly not-instrumented.
/// </summary>
public sealed class ChangeAuditCapture
{
    private readonly List<ChangeAuditRow> _rows = new();
    private readonly Lock _gate = new();
    private volatile bool _instrumented;

    public bool Instrumented => _instrumented;

    public void MarkInstrumented() => _instrumented = true;

    public void Record(string objectType, string objectName, string action, string mode = null, ChangeTarget target = null,
        string detail = null, long? estimatedRows = null, string reason = null)
    {
        var row = new ChangeAuditRow(objectType, objectName, action, mode, target, detail, estimatedRows, reason);
        lock (_gate)
        {
            // A step retried on contention writes these again, and they say the same thing however often it ran. A change does not.
            if (action is "downgraded" or "notChecked" or WouldRefuseException.Action or WouldRefuseException.FailsAction && _rows.Contains(row)) return;
            _rows.Add(row);
        }
    }

    /// <summary>A row a procedure wrote, recorded for this run's target with everything it carries.</summary>
    public void Record(ChangeAuditRow row, ChangeTarget target) =>
        Record(row.ObjectType, row.ObjectName, row.Action, row.Mode, target, row.Detail, row.EstimatedRows, row.Reason);

    public void RecordRan(string objectType, string objectName, ChangeTarget target = null, string reason = null) =>
        Record(objectType, objectName, "ran", target: target, reason: reason);

    /// <summary>Withdraws one row recorded earlier, for a script skipped as unchanged that this run then runs after all.</summary>
    public void Retract(string objectType, string objectName, string action, ChangeTarget target = null)
    {
        lock (_gate)
        {
            var index = _rows.FindLastIndex(r => r.ObjectType == objectType && r.ObjectName == objectName && r.Action == action && r.Target == target);
            if (index >= 0) _rows.RemoveAt(index);
        }
    }

    public IReadOnlyList<ChangeAuditRow> Snapshot()
    {
        lock (_gate) return _rows.ToArray();
    }
}
