// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

namespace SchemaQuench;

/// <summary>
/// Why an object script runs, or would: the <c>reason</c> on its row in the deployment summary (a real run's
/// <c>objectChanges.details</c> row with action <c>ran</c>, a WhatIf's <c>whatIf.wouldApply</c> entry, a drift check's
/// module rows).
/// </summary>
public static class ModuleRunReason
{
    /// <summary>The module is not on the target.</summary>
    public const string Missing = "missing";
    /// <summary>The script's text differs from the text last applied.</summary>
    public const string ScriptChanged = "scriptChanged";
    /// <summary>The script is as last applied, but the module the server renders is not: it was changed on the server.</summary>
    public const string ServerChanged = "serverChanged";
    /// <summary>A view whose table this run changed, so it is created again to take the table's new shape.</summary>
    public const string TableChanged = "tableChanged";
    /// <summary>WhatIf: the script still holds a template query token, which resolves only once the run reaches it.</summary>
    public const string UnresolvedToken = "unresolvedToken";
    /// <summary>The module is on the target but no deploy has stamped the script yet, so it cannot be compared.</summary>
    public const string NotStamped = "notStamped";
    /// <summary>The stamps could not be read (no SELECT on the stamp table, or a read that failed), so it cannot be compared.</summary>
    public const string StampUnreadable = "stampUnreadable";
    /// <summary>The script's name ends in <c>[ALWAYS]</c>.</summary>
    public const string AlwaysName = "alwaysName";
    /// <summary>The script carries a <c>-- SchemaSmith: AlwaysRun</c> comment.</summary>
    public const string AlwaysRunComment = "alwaysRunComment";
    /// <summary>
    /// The script creates no single module the stamp can name, or comes from a folder declared without an ObjectType.
    /// </summary>
    public const string NotAModule = "notAModule";
    /// <summary><c>SkipUnchangedObjects</c> is turned off.</summary>
    public const string SkipUnchangedOff = "skipUnchangedOff";
    /// <summary>The run uses <c>RunScriptsTwice</c>.</summary>
    public const string RunScriptsTwice = "runScriptsTwice";
    /// <summary>The run dropped the module to change one it depends on, and created it again.</summary>
    public const string DependencyDropped = "dependencyDropped";
    /// <summary>
    /// Not a module: the reason on a foreign key's <c>waiting</c> row. Another deploy set the key aside while it rebuilt a table
    /// and is still running; it puts the key back itself, and if it stops first the next deploy does.
    /// </summary>
    public const string SetAsideByARunningDeploy = "setAsideByARunningDeploy";
    /// <summary>
    /// Not a module: the reason on a foreign key's <c>created</c> (or <c>wouldCreate</c>) row. A table rebuild set the key aside
    /// in a run that stopped before putting it back, recorded disabled or not trusted (on PostgreSQL not validated, or not
    /// enforced), and this run put it back enabled and trusted (validated, enforced). Counted
    /// as a change, as any created key is.
    /// </summary>
    public const string RestoredStrongerThanRecorded = "restoredStrongerThanRecorded";
}
