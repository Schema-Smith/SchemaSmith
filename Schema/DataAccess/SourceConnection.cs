// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data.Common;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Schema.Domain;

namespace Schema.DataAccess;

/// <summary>
/// The line an extraction ends on when its source connection cannot be opened: the database, the engine's own words and
/// the setting to check, on one line. The tools throw it as a run the user can fix (exit 2) with the engine's exception
/// inside it for the error log. The lead is DataTongs' released one, so a pipeline matching on it still matches.
/// </summary>
public static class SourceConnection
{
    public enum FailureKind { UnknownDatabase, Credentials, Other }

    public static string FailureMessage(Platform platform, string database, DbException e, bool fromOverride)
    {
        var (number, sqlState) = e switch
        {
            SqlException sql => ((int?)sql.Number, (string)null),
            PostgresException pg => (null, pg.SqlState),
            MySqlException my => (my.Number, null),
            _ => (null, null)
        };
        return Message(database, e.Message, KindOf(platform, number, sqlState), fromOverride);
    }

    // SQL Server 4060 "Cannot open database" (missing, or the login may not use it), 18456 "Login failed"; PostgreSQL 3D000
    // invalid_catalog_name, 42501 no CONNECT on it, 28P01 invalid_password, 28000 invalid_authorization_specification; MySQL and
    // MariaDB 1049 ER_BAD_DB_ERROR, 1044 ER_DBACCESS_DENIED_ERROR (what an account without global rights gets for a missing
    // database too), 1045 ER_ACCESS_DENIED_ERROR. Anything else (unreachable, a refused TLS handshake) points at where and how
    // to connect.
    public static FailureKind KindOf(Platform platform, int? number, string sqlState) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => number switch { 4060 => FailureKind.UnknownDatabase, 18456 => FailureKind.Credentials, _ => FailureKind.Other },
        Platform.PostgreSQL => sqlState switch { "3D000" or "42501" => FailureKind.UnknownDatabase, "28P01" or "28000" => FailureKind.Credentials, _ => FailureKind.Other },
        _ => number switch { 1049 or 1044 => FailureKind.UnknownDatabase, 1045 => FailureKind.Credentials, _ => FailureKind.Other }
    };

    public static string Message(string database, string engineMessage, FailureKind kind, bool fromOverride)
    {
        var words = string.Join(" ", (engineMessage ?? "").Split(['\r', '\n'], System.StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (!words.EndsWith('.')) words += ".";
        var check = fromOverride ? "Check --ConnectionString." : kind switch
        {
            FailureKind.UnknownDatabase => "Check Source:Database, and that Source:User may connect to it.",
            FailureKind.Credentials => "Check Source:User and Source:Password.",
            _ => "Check Source:Server, Source:Port and Source:ConnectionProperties."
        };
        return $"Unable to connect to the source database {database}: {words} {check}";
    }
}
