// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using MySqlConnector;
using Schema.Domain;

namespace Schema.DataAccess;

/// <summary>
/// The transaction a script opened in its own text and left open on the session, which the driver does not know of.
/// </summary>
public static class SessionTransaction
{
    // A routine's BEGIN is told from a transaction's. SQL Server fails the EXEC of a procedure that leaves one open; MySQL and
    // MariaDB do not fail the CALL.
    private static readonly Regex OpensOne = new(
        @"\b(?:BEGIN(?:\s|--[^\n]*\n|/\*.*?\*/)*(?:;|\z|(?:WORK|ISOLATION|READ|DEFERRABLE|NOT\s+DEFERRABLE)\b|(?:DISTRIBUTED\s+)?TRAN(?:SACTION)?\b)|(?:START\s+TRANSACTION|AUTOCOMMIT|IMPLICIT_TRANSACTIONS|ANSI_DEFAULTS|CALL)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Whether a batch's text can open a transaction that outlives it, for a caller that spares the question to the server
    /// after every script. Text built at run time does not show it.
    /// </summary>
    public static bool CanOpenOne(string batch) => OpensOne.IsMatch(batch);

    /// <summary>Whether the session is in a transaction, one the server has already given up on included. Needs no right.</summary>
    public static bool IsOpen(IDbCommand command, Platform platform)
    {
        switch (platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                command.CommandText = "SELECT @@TRANCOUNT";
                return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
            case Platform.PostgreSQL:
                // The time a transaction started: the same twice only inside one. The driver sends two statements of one
                // command as one transaction, so they are two commands.
                command.CommandText = "SELECT now()::text";
                try { return command.ExecuteScalar() is string first && Equals(first, command.ExecuteScalar()); }
                catch (DbException ex) when (ex.SqlState == "25P02") { return true; }
            default:
                // Refused inside a transaction and only there (error 1568), on every version and for every account.
                command.CommandText = "SET TRANSACTION READ WRITE";
                try { command.ExecuteNonQuery(); }
                catch (MySqlException ex) when (ex.Number == 1568) { return true; }
                // Accepted, it waits for the next transaction: this ends the wait.
                command.CommandText = "ROLLBACK";
                command.ExecuteNonQuery();
                return false;
        }
    }

    /// <summary>Rolls back what a script left open. Returns whether there was a transaction; without one nothing is changed.</summary>
    public static bool RollBackIfOpen(IDbCommand command, Platform platform)
    {
        if (!IsOpen(command, platform)) return false;
        command.CommandText = platform.GetBasePlatform() == Platform.SqlServer ? "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION" : "ROLLBACK";
        command.ExecuteNonQuery();
        return true;
    }
}
