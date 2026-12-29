// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using MySqlConnector;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Schema.Utility;

/// <summary>
/// A MySQL or MariaDB event's body as it was written, from SHOW CREATE EVENT. INFORMATION_SCHEMA.EVENTS shows the body with
/// the escapes of its string literals already applied, and a stored procedure cannot read SHOW CREATE EVENT, so extraction
/// reads it here and a deploy hands it to SchemaSmith_EventQuench in _SchemaSmith_LiveEventBodies.
/// </summary>
public static class MySqlEventBody
{
    private const int DatabaseAccessDenied = 1044;
    private const int EventDoesNotExist = 1539;

    /// <summary>
    /// The text after the statement's own DO, or null when there is none. The server writes everything before it, so a DO
    /// inside a quoted name or the comment is stepped over; quotes are doubled there, and a comment's may be escaped.
    /// </summary>
    public static string From(string createEvent)
    {
        if (createEvent == null) return null;
        for (var i = 0; i < createEvent.Length;)
        {
            var ch = createEvent[i];
            if (ch is '\'' or '"' or '`')
            {
                for (i++; i < createEvent.Length && createEvent[i] != ch; i++)
                    if (createEvent[i] == '\\' && ch == '\'') i++;
                i++;
            }
            else if (IsWordChar(ch))
            {
                var start = i;
                while (i < createEvent.Length && IsWordChar(createEvent[i])) i++;
                if (createEvent.AsSpan(start, i - start).Equals("DO", StringComparison.OrdinalIgnoreCase)) return createEvent[i..].TrimStart();
            }
            else i++;
        }
        return null;
    }

    private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch is '_' or '$' || ch > 0x7f;

    /// <summary>The event's body, or null when there is no such event. An account without EVENT on the database is refused.</summary>
    public static string Read(IDbCommand command, string database, string name)
    {
        command.CommandText = $"SHOW CREATE EVENT `{database.Replace("`", "``")}`.`{name.Replace("`", "``")}`";
        try
        {
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            var ordinal = reader.GetOrdinal("Create Event");
            return From(reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal))
                   ?? throw new RunFailedException($"The server did not show the body of event `{name}` (SHOW CREATE EVENT), so it cannot be compared or extracted.");
        }
        catch (MySqlException e) when (e.Number == EventDoesNotExist)
        {
            return null;
        }
        catch (MySqlException e) when (e.Number == DatabaseAccessDenied)
        {
            throw new RunFailedException(AccessDenied(database, name, e.Message), e);
        }
    }

    internal static string AccessDenied(string database, string name, string serverMessage) =>
        $"This account cannot see event `{name}`, so it can neither compare nor change it: {serverMessage.Trim().TrimEnd('.')}. Grant this account EVENT on {database}.";

    /// <summary>
    /// Records the live body of each declared event for the comparison, and returns the declarations to deploy. One that
    /// holds the live body as INFORMATION_SCHEMA shows it, as earlier releases extracted it, takes the server's own text:
    /// it was read as unchanged until now, and deploying it would replace a right event with one of another value.
    /// </summary>
    public static string Capture(IDbCommand command, string database, string eventsJson, Func<string, bool> gateAllows, Action<string> warn)
    {
        var declared = JsonText.ParseArray(eventsJson);
        var live = new Dictionary<string, string>(StringComparer.Ordinal);
        var changed = false;
        foreach (var ev in declared.OfType<JObject>())
        {
            var name = (string)ev["Name"] ?? "";
            var gate = (string)ev["ShouldApplyExpression"];
            if (!string.IsNullOrWhiteSpace(gate) && !gateAllows(gate)) continue;
            var body = Read(command, database, name);
            if (body == null) continue;
            live[name] = body;
            var declaredBody = (string)ev["Definition"] ?? "";
            if (declaredBody == body) continue;
            var sameBody = WithoutEnds(declaredBody) == WithoutEnds(body);
            if (!sameBody && WithoutEnds(declaredBody) != WithoutEnds(CatalogBody(command, database, name) ?? "")) continue;
            ev["Definition"] = body;
            changed = true;
            if (sameBody) continue;
            warn($"  Event `{name}`: the package holds its body with the escapes in its string literals already applied, as earlier releases "
                 + "extracted it, so the server's own body is kept. Extract the event again with SchemaTongs. If the package's text is the one you "
                 + "want, drop the event on the server and deploy again.");
        }
        command.CommandText = "DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LiveEventBodies; CREATE TEMPORARY TABLE _SchemaSmith_LiveEventBodies "
                              + "(Name VARCHAR(64) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY, Definition LONGTEXT NOT NULL) "
                              + "ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4"
                              + (live.Count == 0 ? "" : "; INSERT INTO _SchemaSmith_LiveEventBodies (Name, Definition) VALUES "
                                                        + string.Join(", ", live.Select(l => $"({Literal(l.Key)}, {Literal(l.Value)})")));
        command.ExecuteNonQuery();
        return changed ? declared.ToString(Formatting.None) : eventsJson;
    }

    // The server stores a body without the white space around it or the terminator after it, so one declared with them
    // never matched and was re-created on every deploy.
    private static string WithoutEnds(string body) => body.TrimStart().TrimEnd(' ', '\t', '\r', '\n', ';');

    private static string CatalogBody(IDbCommand command, string database, string name)
    {
        command.CommandText = "SELECT EVENT_DEFINITION FROM INFORMATION_SCHEMA.EVENTS "
                              + $"WHERE EVENT_SCHEMA = {Literal(database)} AND SchemaSmith_IdentifierKey(EVENT_SCHEMA) = SchemaSmith_IdentifierKey({Literal(database)}) "
                              + $"AND EVENT_NAME = {Literal(name)}";
        return command.ExecuteScalar() as string;
    }

    private static string Literal(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";
}
