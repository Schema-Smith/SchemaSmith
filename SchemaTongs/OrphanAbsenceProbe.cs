// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Newtonsoft.Json.Linq;
using Npgsql;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs;

/// <summary>Whether a package file's object was shown to be gone from the database, and if not, why not.</summary>
public sealed record AbsenceProof(bool Proven, string Reason, bool ShownPresent = false)
{
    public static AbsenceProof Gone { get; } = new(true, null);
    public static AbsenceProof NotShown(string reason) => new(false, reason);
    public static AbsenceProof Present { get; } = new(false, null, true);
}

/// <summary>Decides whether a candidate orphan's object is really gone, before its file is deleted or its DROP scripted.</summary>
public interface IOrphanAbsenceProbe
{
    AbsenceProof Prove(string folderName, string filePath);
}

/// <summary>
/// A file is an orphan only when its object is shown to be gone. An object missing from what this run listed may be one the
/// account cannot see, one another session is changing, or one the run could not read: none of those is gone. A table or
/// view is read by name, and only the engine's "does not exist" answer shows it gone; a permission error, a lock wait or
/// anything else does not. An object with no such read (a procedure, a type, a trigger) is shown gone only when its
/// catalog lists every object of its kind to this account, so a missing name there is a real absence. A schema template's
/// files name no schema of their own: their objects are looked for in the schema it was extracted from.
/// </summary>
public sealed class OrphanAbsenceProbe(Func<IDbConnection> openConnection, Platform platform, string database, string sourceSchema = null) : IOrphanAbsenceProbe, IDisposable
{
    private static readonly HashSet<string> ReadableFolders = new(StringComparer.OrdinalIgnoreCase)
        { "Tables", "Views", "SchemaBound Views", "Indexed Views", "Materialized Views" };

    private readonly Dictionary<string, AbsenceProof> _catalogComplete = new(StringComparer.OrdinalIgnoreCase);
    private IDbConnection _connection;

    public AbsenceProof Prove(string folderName, string filePath)
    {
        try
        {
            _connection ??= openConnection();
            return ReadableFolders.Contains(folderName) ? ReadByName(folderName, filePath) : CatalogComplete(folderName);
        }
        catch (DbException e)
        {
            return AbsenceProof.NotShown(e.Message);
        }
    }

    // A file name may stand for more than one object name (a dot in a schema or a name is not encoded), so every reading is
    // tried: the object is present if any is, and gone only when every reading is shown gone.
    private AbsenceProof ReadByName(string folderName, string filePath)
    {
        var candidates = ObjectNames(folderName, filePath);
        if (candidates.Count == 0) return AbsenceProof.NotShown("its object's name could not be read from the file");
        foreach (var (schema, name) in candidates)
            if (ReadOne(schema, name) == AbsenceProof.Present) return AbsenceProof.Present;
        return AbsenceProof.Gone;
    }

    private AbsenceProof ReadOne(string schema, string name)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => $"SELECT TOP (0) 1 FROM {Bracket(schema ?? "dbo")}.{Bracket(name)}",
            Platform.PostgreSQL => $"SELECT 1 FROM {Quote(schema ?? "public")}.{Quote(name)} LIMIT 0",
            _ => $"DO (SELECT 1 FROM {Backtick(database)}.{Backtick(name)} LIMIT 0)",
        };
        try
        {
            command.ExecuteNonQuery();
            return AbsenceProof.Present;
        }
        catch (SqlException e) when (e.Number == 208) { return AbsenceProof.Gone; }
        catch (PostgresException e) when (e.SqlState is "42P01" or "3F000") { return AbsenceProof.Gone; }
        catch (MySqlException e) when (e.Number == 1146) { return AbsenceProof.Gone; }
    }

    // The catalogs that list every object of a kind to this account, so that a name missing from them is gone.
    private AbsenceProof CatalogComplete(string folderName)
    {
        if (_catalogComplete.TryGetValue(folderName, out var known)) return known;
        var proof = platform.GetBasePlatform() switch
        {
            // pg_catalog lists every object to every role, whatever its privileges on the object or its schema.
            Platform.PostgreSQL => AbsenceProof.Gone,
            // SQL Server hides an object from an account without VIEW DEFINITION on it. Holding it on the whole database with
            // no DENY on any object (which the account sees for itself and its roles) shows it every object.
            Platform.SqlServer => Scalar(Schema.DataAccess.CatalogVisibility.SqlServerSeesEveryObject) == 1
                ? AbsenceProof.Gone
                : AbsenceProof.NotShown("this account lacks VIEW DEFINITION on part of the database, and SQL Server hides from it any object it cannot view"),
            _ => MySqlCatalogComplete(folderName),
        };
        _catalogComplete[folderName] = proof;
        return proof;
    }

    // MySQL and MariaDB list a routine, trigger or event only to an account with a right on it; a right held on the whole
    // database (or server) covers every one, so with it the catalog is complete.
    private AbsenceProof MySqlCatalogComplete(string folderName)
    {
        string[] rights = folderName switch
        {
            "Procedures" or "Functions" => ["CREATE ROUTINE", "ALTER ROUTINE", "EXECUTE"],
            "Triggers" => ["TRIGGER"],
            "Events" => ["EVENT"],
            _ => ["SELECT"],
        };
        var privileges = string.Join(", ", rights.Select(r => $"'{r}'"));
        var held = Scalar($@"SELECT COUNT(*) FROM (
            SELECT PRIVILEGE_TYPE FROM information_schema.USER_PRIVILEGES WHERE GRANTEE = CONCAT('''', SUBSTRING_INDEX(CURRENT_USER(), '@', 1), '''@''', SUBSTRING_INDEX(CURRENT_USER(), '@', -1), '''')
            UNION ALL
            SELECT PRIVILEGE_TYPE FROM information_schema.SCHEMA_PRIVILEGES WHERE GRANTEE = CONCAT('''', SUBSTRING_INDEX(CURRENT_USER(), '@', 1), '''@''', SUBSTRING_INDEX(CURRENT_USER(), '@', -1), '''')
                   AND TABLE_SCHEMA = '{database.Replace("'", "''")}') p
          WHERE PRIVILEGE_TYPE IN ({privileges})");
        // A right held through a role, or on a database pattern, shows only in SHOW GRANTS.
        if (held == 0)
        {
            using var command = _connection.CreateCommand();
            if (MySqlGrants.Holds(MySqlGrants.Read(command), database, rights, MySqlGrants.LowerCaseTableNames(command))) held = 1;
        }
        return held > 0
            ? AbsenceProof.Gone
            : AbsenceProof.NotShown($"this account holds no right over all the {folderName.ToLowerInvariant()} in the database, so the server lists only the ones it has a right on");
    }

    // A table file declares its name; any other file is named by the extraction's encoding of schema.name (or name alone
    // on the MySQL family), which leaves a dot inside a name as it is.
    private List<(string Schema, string Name)> ObjectNames(string folderName, string filePath)
    {
        var names = new List<(string Schema, string Name)>();
        if (folderName.Equals("Tables", StringComparison.OrdinalIgnoreCase) && filePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            JObject json;
            // A file that is not a table declaration names no object: it cannot be shown gone, and is kept.
            try
            {
                json = JObject.Parse(FileWrapper.GetFromFactory().ReadAllText(filePath));
            }
            catch (Newtonsoft.Json.JsonException) { return names; }
            catch (IOException) { return names; }
            var declared = Unwrap(json.Value<string>("Name"));
            var schema = Unwrap(json.Value<string>("Schema"));
            if (sourceSchema != null && (string.IsNullOrEmpty(schema) || schema == SchemaDefaultResolver.SchemaNameToken)) schema = sourceSchema;
            // A name built from a token is not the name to look for.
            if (!string.IsNullOrEmpty(declared) && !$"{schema}.{declared}".Contains("{{", StringComparison.Ordinal)) names.Add((schema, declared));
            return names;
        }
        var stem = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrEmpty(stem)) return names;
        if (platform.GetBasePlatform() == Platform.MySQL)
        {
            names.Add((null, FileNameEncoder.Decode(stem)));
            return names;
        }
        if (sourceSchema != null) names.Add((sourceSchema, FileNameEncoder.Decode(stem)));
        for (var dot = stem.IndexOf('.'); dot >= 0; dot = stem.IndexOf('.', dot + 1))
            names.Add((FileNameEncoder.Decode(stem[..dot]), FileNameEncoder.Decode(stem[(dot + 1)..])));
        if (names.Count == 0) names.Add((null, FileNameEncoder.Decode(stem)));
        return names;
    }

    private long Scalar(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public void Dispose() => _connection?.Dispose();

    // The engine's own quoting, undone exactly: a doubled closing quote inside is one character of the name.
    private string Unwrap(string name)
    {
        var text = name?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length < 2) return text;
        var (open, close) = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => ('[', ']'),
            Platform.PostgreSQL => ('"', '"'),
            _ => ('`', '`'),
        };
        return text[0] == open && text[^1] == close ? text[1..^1].Replace($"{close}{close}", $"{close}") : text;
    }
    private static string Bracket(string name) => "[" + name.Replace("]", "]]") + "]";
    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    private static string Backtick(string name) => "`" + name.Replace("`", "``") + "`";
}
