// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// The transaction a package's script leaves open on the deploy's session. What runs after it runs inside it, and the server
/// rolls all of that back when the session closes. One watch follows one list of scripts: a script that fails or skips itself
/// loses its own transaction at once, one opened by a script and ended by a later one of the list is left alone, and one
/// still open at the end of the list is refused.
/// </summary>
internal sealed class OpenTransaction(Platform platform)
{
    private readonly List<SqlScript> _ran = [];
    private SqlScript _openedBy;

    /// <summary>The scripts that ran, first to last. Any of them can have lost its work when the transaction is refused.</summary>
    public IReadOnlyList<SqlScript> Ran => _ran;

    public void AfterApplied(IDbCommand command, SqlScript script)
    {
        _ran.Add(script);
        if (_openedBy == null && !script.Batches.Any(SessionTransaction.CanOpenOne)) return;
        _openedBy = SessionTransaction.IsOpen(command, platform) ? _openedBy ?? script : null;
    }

    /// <summary>
    /// After a script that skipped itself or failed. Returns true when the deploy cannot go on: the transaction is an earlier
    /// script's, and a failure in it leaves that script's work undone.
    /// </summary>
    public bool AfterStopped(IDbCommand command, SqlScript script, bool skipped, Action<string> log)
    {
        if (command.Connection is { State: not ConnectionState.Open }) return false;
        if (_openedBy != null) return !skipped || platform.GetBasePlatform() == Platform.PostgreSQL;
        try
        {
            if (SessionTransaction.RollBackIfOpen(command, platform)) log($"    Rolled back the transaction that {script.LogPath} left open");
        }
        catch (DbException)
        {
            // The script's own error is the one to report; a transaction still there is found at the end of the list.
        }
        return false;
    }

    /// <summary>Whether a transaction is open after the list's last script. Not asked when no script ran.</summary>
    public bool IsLeftOpen(IDbCommand command) => _ran.Count > 0 && SessionTransaction.IsOpen(command, platform);

    /// <summary>Rolls the transaction back, and fails the script that opened it. Returns that script.</summary>
    public SqlScript Refuse(IDbCommand command)
    {
        SessionTransaction.RollBackIfOpen(command, platform);
        var culprit = _openedBy ?? _ran[^1];
        var after = _ran.Skip(_ran.IndexOf(culprit) + 1).Select(s => Path.GetFileName(s.LogPath)).ToList();
        culprit.HasBeenQuenched = false;
        culprit.Error = new InvalidOperationException(
            (_openedBy != null ? $"{Path.GetFileName(culprit.LogPath)} left a transaction open" : $"A transaction was still open after the last script, {Path.GetFileName(culprit.LogPath)}")
            + ". It was rolled back, so nothing done in it is stored"
            + (after.Count > 0 ? $", the work of the scripts that ran after it included: {string.Join(", ", after)}" : "")
            + ". Commit or roll back in the script that opens the transaction, leave autocommit on, and deploy again.");
        return culprit;
    }
}
