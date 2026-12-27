// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using System.Xml.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace Schema.Utility;

/// <summary>
/// The one way package and data JSON is read: strings stay strings. Newtonsoft's default turns any string that looks
/// like an ISO date into a <see cref="System.DateTime"/> in the host's time zone, so a value read and written back
/// changed its text, and changed it differently on each machine -- a custom property, a JSON-schema enum, a deploy
/// payload, a delivered row.
/// </summary>
public static class JsonText
{
    /// <summary>Settings for <see cref="JsonConvert.DeserializeObject(string, System.Type, JsonSerializerSettings)"/>.</summary>
    public static JsonSerializerSettings Settings(JsonSerializerSettings settings = null)
    {
        settings ??= new JsonSerializerSettings();
        settings.DateParseHandling = DateParseHandling.None;
        return settings;
    }

    public static JToken Parse(string json)
    {
        using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
        var token = JToken.ReadFrom(reader);
        // The same trailing-content check JToken.Parse makes.
        while (reader.Read())
            if (reader.TokenType != JsonToken.Comment)
                throw new JsonReaderException("Additional text found in JSON string after finishing deserializing object.");
        return token;
    }

    /// <summary>
    /// The key as the file spells it, or <paramref name="name"/> where it has none. The package loader takes a key in any
    /// case, so a reader of the raw JSON that looked for one spelling missed what the deploy uses, and a writer added the
    /// key a second time.
    /// </summary>
    public static string Key(JObject json, string name) =>
        json.Property(name, System.StringComparison.OrdinalIgnoreCase)?.Name ?? name;

    public static JObject ParseObject(string json) =>
        Parse(json) as JObject ?? throw new JsonReaderException("Error reading JObject: the JSON is not an object.");

    public static JArray ParseArray(string json) =>
        Parse(json) as JArray ?? throw new JsonReaderException("Error reading JArray: the JSON is not an array.");

    public static T Deserialize<T>(string json, JsonSerializerSettings settings = null) =>
        JsonConvert.DeserializeObject<T>(json, Settings(settings));

    /// <summary><see cref="JsonConvert.DeserializeXNode(string, string)"/> without the date conversion.</summary>
    public static XDocument ToXDocument(string json, string rootElement) =>
        JsonConvert.DeserializeObject<XDocument>(json,
            Settings(new JsonSerializerSettings { Converters = { new XmlNodeConverter { DeserializeRootElementName = rootElement } } }));

    /// <summary>Whether the text is one JSON value by the standard's own grammar, as the database engines read it.</summary>
    public static bool IsJson(string text)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(text, new System.Text.Json.JsonDocumentOptions { MaxDepth = 1000 });
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>Whether the object's member is a string holding exactly this text, rather than the value the text is.</summary>
    public static bool IsStringOf(string json, string member, string text)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json, new System.Text.Json.JsonDocumentOptions { MaxDepth = 1000 });
        return document.RootElement.GetProperty(member) is { ValueKind: System.Text.Json.JsonValueKind.String } value && value.GetString() == text;
    }

    /// <summary>
    /// The JSON text with the whitespace between tokens removed. Done on the text, not by parsing and writing it back,
    /// so every number keeps its digits exactly as written; whitespace inside a string is kept.
    /// </summary>
    public static string Minify(string json)
    {
        if (string.IsNullOrEmpty(json)) return json;
        var sb = new System.Text.StringBuilder(json.Length);
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var ch = json[i];
            if (inString)
            {
                sb.Append(ch);
                if (ch == '\\' && i + 1 < json.Length) sb.Append(json[++i]);
                else if (ch == '"') inString = false;
            }
            else if (ch == '"')
            {
                inString = true;
                sb.Append(ch);
            }
            else if (!char.IsWhiteSpace(ch))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// The JSON text with each lone half of a surrogate pair written as its <c>\uXXXX</c> escape. SQL Server's FOR JSON
    /// writes one as the raw code unit, which a UTF-8 file cannot hold; the escape reads back as the same code unit.
    /// A lone half cannot stand outside a string in valid JSON, so the text is not parsed.
    /// </summary>
    public static string EscapeLoneSurrogates(string json)
    {
        var first = FirstLoneSurrogate(json);
        if (first < 0) return json;
        var sb = new System.Text.StringBuilder(json, 0, first, json.Length + 16);
        for (var i = first; i < json.Length; i++)
        {
            var ch = json[i];
            if (IsPairAt(json, i))
            {
                sb.Append(ch).Append(json[++i]);
                continue;
            }
            if (char.IsSurrogate(ch))
                sb.Append("\\u").Append(((int)ch).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
            else
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static bool IsPairAt(string text, int i) => char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);

    private static int FirstLoneSurrogate(string text)
    {
        if (string.IsNullOrEmpty(text)) return -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (IsPairAt(text, i)) i++;
            else if (char.IsSurrogate(text[i])) return i;
        }
        return -1;
    }
}
