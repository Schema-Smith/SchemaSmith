// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace Schema.Utility;

/// <summary>
/// What a delivery asks about the rows of a Json content file, read in one pass and kept as long as the text is. Each question
/// used to read the whole file into objects again, which took longer than the server did for a file of 100,000 rows.
/// </summary>
internal sealed class JsonRowFacts
{
    private static readonly ConditionalWeakTable<string, JsonRowFacts> Known = [];
    private static readonly Regex PlainWholeNumber = new(@"^-?[0-9]{1,15}\z", RegexOptions.CultureInvariant);

    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly HashSet<string> _notWhole = new(StringComparer.Ordinal);
    private readonly List<string> _structures = [];

    /// <summary>The keys of all rows.</summary>
    internal IReadOnlySet<string> Names => _names;

    /// <summary>The keys that hold, in some row, a value other than null and a whole number written in at most 15 digits.</summary>
    internal IReadOnlySet<string> NotWhole => _notWhole;

    /// <summary>The keys that hold an object or an array in some row, in the order the text has them.</summary>
    internal IReadOnlyList<string> Structures => _structures;

    /// <summary>For each row how many keys it has, and those that are not null. Rows with the same keys share one set.</summary>
    internal List<(int Named, HashSet<string> Carried)> Rows { get; } = [];

    /// <summary>Whether the array holds something that is not a row.</summary>
    internal bool HoldsOther { get; private set; }

    /// <exception cref="JsonReaderException">The text is not a Json array.</exception>
    internal static JsonRowFacts Of(string content) => Known.GetValue(content, Read);

    private static JsonRowFacts Read(string content)
    {
        var facts = new JsonRowFacts();
        var shapes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using var reader = new JsonTextReader(new StringReader(content.TrimStart('\uFEFF').Trim())) { DateParseHandling = DateParseHandling.None };
        if (!Next(reader) || reader.TokenType != JsonToken.StartArray)
            throw new JsonReaderException("Error reading JArray: the JSON is not an array.");
        while (Next(reader) && reader.TokenType != JsonToken.EndArray)
        {
            if (reader.TokenType == JsonToken.StartObject) facts.ReadRow(reader, shapes);
            else
            {
                facts.HoldsOther = true;
                reader.Skip();
            }
        }
        if (reader.TokenType != JsonToken.EndArray) throw new JsonReaderException("Unexpected end of content while loading JArray.");
        if (Next(reader)) throw new JsonReaderException("Additional text found in JSON string after finishing deserializing object.");
        return facts;
    }

    private void ReadRow(JsonTextReader reader, Dictionary<string, HashSet<string>> shapes)
    {
        // The last of two values for one key counts, as it does for an object that is read whole.
        var values = new List<(string Name, bool IsNull, bool IsWhole, bool IsStructure)>();
        while (Next(reader) && reader.TokenType != JsonToken.EndObject)
        {
            var name = (string)reader.Value;
            if (!Next(reader)) break;
            var isStructure = reader.TokenType is JsonToken.StartObject or JsonToken.StartArray;
            var isNull = reader.TokenType is JsonToken.Null or JsonToken.Undefined;
            var value = (name, isNull, isNull || (reader.TokenType is JsonToken.Integer or JsonToken.String && PlainWholeNumber.IsMatch(reader.Value!.ToString()!)), isStructure);
            if (isStructure) reader.Skip();
            var same = values.FindIndex(v => v.Name == name);
            if (same < 0) values.Add(value);
            else values[same] = value;
        }
        if (reader.TokenType != JsonToken.EndObject) throw new JsonReaderException("Unexpected end of content while loading JObject.");

        foreach (var (name, _, isWhole, isStructure) in values)
        {
            _names.Add(name);
            if (!isWhole) _notWhole.Add(name);
            if (isStructure && !_structures.Contains(name)) _structures.Add(name);
        }
        var carried = values.Where(v => !v.IsNull).Select(v => v.Name).ToList();
        var shape = string.Join("\u0001", carried);
        if (!shapes.TryGetValue(shape, out var set)) shapes[shape] = set = carried.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Rows.Add((values.Count, set));
    }

    private static bool Next(JsonTextReader reader)
    {
        while (reader.Read())
            if (reader.TokenType != JsonToken.Comment) return true;
        return false;
    }
}
