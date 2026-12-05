// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data.Common;
using System.Linq;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Schema.Domain;

namespace Schema.Utility;

/// <summary>
/// The account could not install or replace SchemaSmith's helper routines in the database: what the tool was doing, the
/// engine's own words, and what would let it. The run cannot go on, but nothing about it is a defect, so the tools print
/// the message alone rather than a stack trace.
/// </summary>
public sealed class KindleRefusedException(string message, Exception inner) : Exception(message, inner)
{
    // 3701 is "does not exist or you do not have permission": the kindle drops a routine only when it exists, so for the
    // kindle it is the permission.
    private static readonly int[] SqlServerRefusals = [229, 230, 262, 297, 300, 916, 2760, 3701, 15247];
    /// <summary>The one section every tool's refusal points at; SchemaTongs' and DataTongs' privileges sections link to it.</summary>
    public const string SectionName = "Installing the helpers";

    private static readonly int[] MySqlRefusals = [1044, 1142, 1143, 1227, 1370, 1419];

    /// <summary>The engine refused the statement for want of a right: not contention, not a defect.</summary>
    public static bool IsRefusal(Exception e)
    {
        for (var x = e; x != null; x = x.InnerException)
        {
            switch (x)
            {
                case SqlException s when SqlServerRefusals.Contains(s.Number):
                case MySqlException m when MySqlRefusals.Contains(m.Number):
                case PostgresException p when p.SqlState == "42501":
                    return true;
            }
        }
        return false;
    }

    public static KindleRefusedException For(Platform platform, string database, string currentStamp, Exception e)
    {
        var engine = EngineMessage(e);
        var state = string.IsNullOrEmpty(currentStamp)
            ? "it has none yet"
            : "the ones there were installed by another SchemaSmith version, or with other settings, and must be replaced";
        var grant = Grant(platform) + ", or run once as an account that can: any deploy or extraction by it installs them.";
        return new KindleRefusedException(
            $"SchemaSmith installs its helper routines in {database} before it uses them, and {state}; this account could not do that: "
            + $"{engine} {grant} See \"{SectionName}\" in the SchemaQuench reference.", e);
    }

    /// <summary>
    /// The least an account needs to install or replace the helpers, as measured on each engine (every right left out in
    /// turn, on a fresh database and on one an older version kindled). The privileges reference states the same; a test
    /// holds the two together.
    /// </summary>
    public static string Grant(Platform platform) => platform switch
    {
        Platform.MySQL => "Grant this account CREATE, ALTER, CREATE ROUTINE, ALTER ROUTINE, INSERT, DELETE and CREATE TEMPORARY TABLES on the database "
                          + "and PROCESS on the server (with binary logging on, also SUPER or log_bin_trust_function_creators=1; and, from MySQL 8.0, "
                          + "SYSTEM_USER when the helpers there were installed by an account that holds it, such as root)",
        Platform.MariaDb => "Grant this account CREATE, ALTER, CREATE ROUTINE, ALTER ROUTINE, INSERT, DELETE and CREATE TEMPORARY TABLES on the database "
                            + "(with binary logging on, also SUPER or log_bin_trust_function_creators=1)",
        Platform.SqlServer => "Grant this account CREATE PROCEDURE, CREATE FUNCTION and CREATE TABLE in the database, with CREATE SCHEMA (or ALTER ANY "
                              + "SCHEMA) where the helpers are not there yet; to replace helpers another account installed, also ALTER ANY SCHEMA, EXECUTE, "
                              + "SELECT, INSERT, UPDATE and DELETE",
        Platform.PostgreSQL => "Grant this account CREATE on the database where the helpers are not there yet; helpers another role installed can "
                               + "be replaced only by that role or a member of it",
        _ => "Grant this account the right to create and replace routines and tables in the SchemaSmith schema of this database",
    };

    /// <summary>The account could not even read whether the helpers are current: SchemaSmith's tables are closed to it.</summary>
    public static KindleRefusedException ForRead(Platform platform, string database, Exception e) =>
        new($"SchemaSmith reads its helper routines' stamp in {database} before it uses them, and this account could not: {EngineMessage(e)} "
            + "Grant this account SELECT on SchemaSmith's tables there and EXECUTE on its routines (enough when the helpers are current), "
            + $"or, to install or replace them, see \"{SectionName}\" in the SchemaQuench reference.", e);

    private static string EngineMessage(Exception e)
    {
        for (var x = e; x != null; x = x.InnerException)
            if (x is DbException db) return db.Message.TrimEnd('.') + ".";
        return e.Message;
    }
}

/// <summary>A kindle script that the engine would not run, with the script's name.</summary>
public sealed class KindleScriptException(string message, Exception inner) : Exception(message, inner);
