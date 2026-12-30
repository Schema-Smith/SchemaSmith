// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using Schema.Domain.Settings;

namespace Schema.Settings;

// Configured is the value compared; Running is the value in effect when a change waits for a restart. Exists is false for a
// name the server does not have, and UnfixableReason then says why (or why the setting cannot be changed here).
public sealed record SettingReading(bool Exists, string Configured, string Running, bool? PendingRestart, string UnfixableReason)
{
    // The declared value can be configured and not running because a restart has yet to apply it, or because the server runs
    // that setting at a value of its own. True only for the first.
    public bool StillWaiting { get; init; }

    // Why a fix cannot be made from here, for a setting that can still be compared: one that is only reported stays drift.
    public string FixRefusal { get; init; }

    public static SettingReading Missing(string reason) => new(false, null, null, null, reason);
}

/// <summary>One catalog a setting lives in, on one engine: how to read a setting, compare it, and change it.</summary>
public interface ISettingDescriptor
{
    string Kind { get; }
    SettingScope Scope { get; }

    // False where the change is in effect now but lost at the next restart (SET GLOBAL, DBCC TRACEON).
    bool PersistsAcrossRestart { get; }

    SettingReading Read(IDbCommand cmd, string name, string database);
    bool Equivalent(string declared, SettingReading current);

    // Throws a DbException when the engine refuses the change, or SettingValueException for a value it would never take.
    void Apply(IDbCommand cmd, string name, string value, string database);

    // Lower runs first: one change can undo another (MySQL: a character set resets the collation).
    int ApplyOrder(string name) => 0;

    // What to do so a change that a restart loses is kept; null when there is nothing to add.
    string RevertAdvice(string name) => null;

    // Every setting this catalog holds for the server (or the database), for extraction: its value, whether that is the
    // engine's default, and whether it names this machine (a path, a host, a port) rather than a class of server.
    IEnumerable<CapturedSetting> Enumerate(IDbCommand cmd, string database);

    // SQL a package can run on every deploy to bring the setting to the value: compare-then-set where the set is not
    // already harmless to repeat.
    string RenderScript(string name, string value, string database);
}

public sealed record CapturedSetting(string Kind, string Name, string Value, bool IsDefault, bool IsMachineIdentity = false);

public sealed class SettingValueException(string message) : Exception(message);

// The server cannot take the change at all from here (a read-only variable without SET PERSIST_ONLY).
public sealed class SettingUnfixableException(string message) : Exception(message);
