// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Globalization;
using Schema.Configuration;
using Schema.Domain;

namespace Schema.DataAccess;

/// <summary>
/// The deploy settings the MySQL and MariaDB table procedures read from session variables. Those engines give a procedure
/// parameter no default, so adding one would break every direct caller; on SQL Server and PostgreSQL the same values are
/// defaulted parameters of the procedures instead.
/// </summary>
/// <remarks>
/// The procedures apply exactly what they are given and nothing a connection happened to carry, so <see cref="Apply"/> sets
/// every variable, the neutral ones included: a pooled connection keeps its session variables, and a stale rebuild policy
/// of ALWAYS would rebuild tables that never asked for it. Call it before each call to a table procedure. The defaults
/// here are the neutral values: no rebuild, OnlineApply off, every change allowed, nothing captured.
/// </remarks>
public sealed record MySqlQuenchSession
{
    /// <summary>The resolved upper-tier policy (see <see cref="PolicyCascade.ResolveCascadedPolicy"/>); null is NEVER.</summary>
    public RebuildPolicy RebuildPolicy { get; init; }

    /// <summary>OFF, PREFER or REQUIRE.</summary>
    public string OnlineApply { get; init; } = "OFF";

    public DestructivePolicy Destructive { get; init; } = DestructivePolicy.From(DestructivePolicy.Allow, null);

    public bool CaptureWouldDrop { get; init; }

    public bool DropPeriodsRemovedFromProduct { get; init; }

    /// <summary>
    /// False keeps a foreign key the package does not declare, so a table rebuild that would lose one is refused. The
    /// foreign-key procedure has its own parameter for the drop itself; give both the same value.
    /// </summary>
    public bool DropForeignKeysRemovedFromProduct { get; init; } = true;

    /// <summary>
    /// MariaDB only. KEEP opts into altering a system-versioned table; the engine then applies the DDL to the stored history
    /// as well, rewriting it to a shape it never had. Anything else leaves the engine's refusal, so the conservative answer
    /// needs no configuration and the destructive one has to be asked for.
    /// </summary>
    public string SystemVersioningAlterHistory { get; init; } = "";

    /// <summary>warn or fail.</summary>
    public string UnsupportedFeaturePolicy { get; init; } = "warn";

    /// <summary>A drift check counts a drop that a foreign key in another database would stop; a deploy and a preview refuse it.</summary>
    public bool DriftCheck { get; init; }

    /// <summary>One statement that sets every variable the table procedures read.</summary>
    public string SetStatement()
    {
        var online = (OnlineApply ?? "").Trim().ToUpperInvariant();
        if (online.Length == 0) online = "OFF";
        if (online is not ("OFF" or "PREFER" or "REQUIRE"))
            throw new ArgumentException($"OnlineApply must be Off, Prefer or Require, not '{OnlineApply}'.");
        var unsupported = (UnsupportedFeaturePolicy ?? "").Trim().ToLowerInvariant();
        if (unsupported.Length == 0) unsupported = "warn";
        if (unsupported is not ("warn" or "fail"))
            throw new ArgumentException($"UnsupportedFeaturePolicy must be warn or fail, not '{UnsupportedFeaturePolicy}'.");
        var policy = RebuildPolicy ?? new RebuildPolicy();
        var destructive = Destructive ?? DestructivePolicy.From(DestructivePolicy.Allow, null);

        return "SET @ss_rebuild_policy_mode = " + Literal((policy.Mode ?? "NEVER").Trim().ToUpperInvariant())
             + ", @ss_rebuild_policy_threshold = " + (policy.Threshold?.ToString(CultureInfo.InvariantCulture) ?? "NULL")
             + ", @ss_rebuild_policy_on_order_mismatch = " + (policy.OnOrderMismatch ? "1" : "0")
             + ", @ss_system_versioning_alter_history = " + Literal((SystemVersioningAlterHistory ?? "").Trim().ToUpperInvariant())
             + ", @ss_drop_periods_removed = " + (DropPeriodsRemovedFromProduct ? "1" : "0")
             + ", @ss_drop_foreign_keys_removed = " + (DropForeignKeysRemovedFromProduct ? "1" : "0")
             + ", @ss_capture_would_drop = " + (CaptureWouldDrop ? "1" : "0")
             + ", @ss_online_apply = " + Literal(online)
             + ", @ss_drift_check = " + (DriftCheck ? "1" : "0")
             + ", @schemasmith_destructive_policy = " + Literal(destructive.Policy)
             + ", @schemasmith_accept_destructive = " + Literal(destructive.AcceptedForSql)
             + ", @schemasmith_unsupported_policy = " + Literal(unsupported);
    }

    public void Apply(IDbCommand command)
    {
        command.Parameters.Clear();
        command.CommandText = SetStatement();
        command.ExecuteNonQuery();
    }

    // Backslash is an escape in a MySQL string literal, so it is doubled along with the quote.
    private static string Literal(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";
}
