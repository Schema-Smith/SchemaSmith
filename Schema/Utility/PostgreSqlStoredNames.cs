// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Schema.Utility;

/// <summary>
/// A name as PostgreSQL stores it: its first 63 bytes, never half a letter. The catalog holds only the stored name, so a
/// longer declared name is looked for by it.
/// </summary>
public static class PostgreSqlStoredNames
{
    public const int MaxBytes = 63;

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
        { "Name", "OldName", "Schema", "RelatedTableSchema", "RelatedTable", "ReplicaIdentityIndex", "Tablespace" };

    private static readonly HashSet<string> Lists = new(StringComparer.OrdinalIgnoreCase)
        { "Columns", "Column", "IndexColumns", "IncludeColumns", "RelatedColumns", "SetNullColumns", "StatisticsColumns", "Roles", "MatchColumns" };

    // A literal is matched so that a word inside one is not.
    private static readonly Regex NameInList = new(@"'(?:[^']|'')*'|""(?:[^""]|"""")+""|[^\W\d][\w$]*", RegexOptions.Compiled);

    /// <summary>Whether a stored name can be what is left of a longer one. A letter takes up to four bytes, so a cut leaves 60 to 63.</summary>
    internal static bool MayBeCut(string stored) => Encoding.UTF8.GetByteCount(stored) > MaxBytes - 4;

    public static string Of(string name)
    {
        if (name == null || Encoding.UTF8.GetByteCount(name) <= MaxBytes) return name;
        var stored = new StringBuilder();
        var bytes = 0;
        foreach (var letter in name.EnumerateRunes())
        {
            bytes += letter.Utf8SequenceLength;
            if (bytes > MaxBytes) break;
            stored.Append(letter.ToString());
        }
        return stored.ToString();
    }

    /// <summary>
    /// The declared model with each name as it is stored, and with each name in a column list. Expressions stay as they are:
    /// the server cuts the names in those itself. <paramref name="onCut"/> gets each cut name and what is stored for it.
    /// </summary>
    public static string InModel(string json, Action<string, string> onCut)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;
        using var reader = new JsonTextReader(new System.IO.StringReader(json));
        reader.DateParseHandling = DateParseHandling.None;
        var model = JToken.ReadFrom(reader);
        var changed = false;
        foreach (var property in ((JContainer)model).DescendantsAndSelf().OfType<JProperty>().Where(p => p.Value.Type == JTokenType.String).ToList())
        {
            var declared = (string)property.Value;
            var stored = Names.Contains(property.Name) ? OfDelimited(declared, onCut)
                : Lists.Contains(property.Name) ? InList(declared, onCut)
                : declared;
            if (stored == declared) continue;
            property.Value = stored;
            changed = true;
        }
        return changed ? model.ToString() : json;
    }

    /// <summary>A name as the package writes it, bare or in double quotes.</summary>
    public static string OfIdentifier(string name) => name == null ? null : OfDelimited(name, (_, _) => { });

    /// <summary>A comma-separated list of names, each as it is stored.</summary>
    public static string InList(string names) => names == null ? null : InList(names, (_, _) => { });

    private static string InList(string names, Action<string, string> onCut) =>
        NameInList.Replace(names, m => m.Value[0] == '\'' ? m.Value : OfDelimited(m.Value, onCut));

    private static string OfDelimited(string name, Action<string, string> onCut)
    {
        var quoted = name.Length > 1 && name[0] == '"' && name[^1] == '"';
        var bare = quoted ? name[1..^1].Replace("\"\"", "\"") : name;
        var stored = Of(bare);
        if (stored == bare) return name;
        onCut(bare, stored);
        return quoted ? $"\"{stored.Replace("\"", "\"\"")}\"" : stored;
    }
}
