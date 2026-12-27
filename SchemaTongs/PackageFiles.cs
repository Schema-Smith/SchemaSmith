// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs;

/// <summary>
/// The package files an extraction reads and writes back: Product.json, Template.json and the table files. Each is read
/// as the deploy reads it, by its platform's type and refusing a key it does not know. Read as the base type, a SQL Server
/// template lost its ServerToQuench on write-back; read leniently, any key a file held that the type does not declare was
/// dropped without a word. Keys kept for the package's own use go under Extensions, which every reader takes as it is.
/// </summary>
internal static partial class PackageFiles
{
    internal static Template ReadTemplate(string path, Platform platform) =>
        WithFile(path, text => PlatformDeserializer.DeserializeTemplate(text, platform));

    internal static Product ReadProduct(string path) =>
        WithFile(path, text => JsonText.Deserialize<Product>(text, new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error })
                               ?? throw new JsonSerializationException("the file is empty"));

    private static T WithFile<T>(string path, Func<string, T> read)
    {
        var text = FileWrapper.GetFromFactory().ReadAllText(path);
        try
        {
            return read(text);
        }
        catch (JsonException e)
        {
            throw new JsonSerializationException($"Error parsing {path}: {e.Message}", e);
        }
    }

    /// <summary>
    /// Every key in the package files this run may write back that the deploy would refuse, and every such file that cannot
    /// be read at all: each named with its file, path and position. Empty when the run may go on.
    /// </summary>
    internal static IReadOnlyList<string> Problems(string productPath, string templatePath, Platform platform, bool tables)
    {
        var problems = new List<string>();
        var file = FileWrapper.GetFromFactory();
        Check(Path.Join(productPath, "Product.json"), text => JsonText.Deserialize<Product>(text, new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error }),
            "Correct it", problems);
        Check(Path.Join(templatePath, "Template.json"), text => PlatformDeserializer.DeserializeTemplate(text, platform), "Correct it", problems);
        var tableDir = Path.Join(templatePath, "Tables");
        if (tables && DirectoryWrapper.GetFromFactory().Exists(tableDir))
            foreach (var path in DirectoryWrapper.GetFromFactory().GetFiles(tableDir, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                Check(path, text => PlatformDeserializer.DeserializeTable(text, platform), "Correct it, or delete it to have the table extracted fresh", problems);
        return problems;

        void Check(string path, Action<string> deserialize, string howToGoOn, List<string> found)
        {
            if (!file.Exists(path)) return;
            var text = file.ReadAllText(path);
            JToken original;
            try
            {
                original = JToken.Parse(text, new JsonLoadSettings { LineInfoHandling = LineInfoHandling.Load });
            }
            catch (JsonReaderException e)
            {
                found.Add($"{path} cannot be read: {e.Message} {howToGoOn}.");
                return;
            }

            // Newtonsoft stops at the first unknown key: each is taken out of a copy in turn, so every one is named.
            var working = original.DeepClone();
            for (var guard = 0; guard < 1000; guard++)
            {
                var read = working.ToString(Formatting.None);
                try
                {
                    deserialize(read);
                    return;
                }
                catch (JsonSerializationException e) when (MemberNotFound().Match(e.Message) is { Success: true } m && Offending(working, read, m.Groups[1].Value, e) is { } property)
                {
                    var at = original.SelectToken(property.Path) as IJsonLineInfo;
                    var where = at?.HasLineInfo() == true ? $", line {at.LineNumber}, position {at.LinePosition}" : "";
                    found.Add($"{path}: unexpected property '{m.Groups[1].Value}'. Path '{property.Path}'{where}.");
                    property.Remove();
                }
                catch (JsonException e)
                {
                    found.Add($"{path} cannot be read: {InTheFile(e, original, read)} {howToGoOn}.");
                    return;
                }
            }
        }
    }

    /// <summary>
    /// What the package holds under a name that differs only in case from one this run writes, each with what to do about it.
    /// Where the disk keeps case apart, the run would write a second folder beside it. Paths are below the package's folder.
    /// </summary>
    internal static IReadOnlyList<string> OtherSpellings(string productPath, IReadOnlyCollection<string> folders, IReadOnlyCollection<string> files)
    {
        if (FileSystemCase.IsIgnoredIn(productPath)) return [];
        var directory = DirectoryWrapper.GetFromFactory();
        var written = folders.Concat(files).Select(Names).SelectMany(n => n.Select((_, i) => string.Join('/', n[..(i + 1)]))).ToHashSet(StringComparer.Ordinal);
        var found = new List<string>();
        foreach (var (path, isFile) in folders.Select(f => (f, false)).Concat(files.Select(f => (f, true))))
        {
            var names = Names(path);
            List<string> parents = [""];
            for (var i = 0; i < names.Length; i++)
            {
                var name = string.Join('/', names[..(i + 1)]);
                var there = parents.SelectMany(p => In(p, isFile && i == names.Length - 1).Where(n => n.Equals(names[i], StringComparison.OrdinalIgnoreCase))
                    .Select(n => p == "" ? n : $"{p}/{n}")).Where(p => p == name || !written.Contains(p)).ToList();
                found.AddRange(there.Where(p => Path.GetFileName(p) != names[i])
                    .Select(p => there.Contains(name) ? $"move what is in '{p}' into '{name}'" : $"rename '{p}' to '{name}'"));
                parents = there;
            }
        }
        return found.Distinct().Order(StringComparer.Ordinal).ToList();

        static string[] Names(string path) => path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);

        IEnumerable<string> In(string folder, bool isFile)
        {
            var path = Path.Join(productPath, folder);
            if (!directory.Exists(path)) return [];
            return (isFile ? directory.GetFiles(path, "*", SearchOption.TopDirectoryOnly) : directory.GetDirectories(path, "*", SearchOption.TopDirectoryOnly))
                .Select(Path.GetFileName);
        }
    }

    // A column, index or other item is read by its platform's converter, which reports the path from the item ("Description",
    // not "ForeignKeys[0].Description"), so a key of that name the deploy accepts elsewhere in the file matched it too. The
    // position is the reader's in the text that was read: the refused key is the last of that name to start before it.
    // What is under Extensions is the package's own and is never the one refused.
    private static JProperty Offending(JToken working, string read, string member, JsonSerializationException e)
    {
        if (e.LineNumber <= 0) return null;
        var parsed = JToken.Parse(read, new JsonLoadSettings { LineInfoHandling = LineInfoHandling.Load });
        var refused = (parsed as JContainer)?.Descendants().OfType<JProperty>()
            .Where(p => p.Name == member && !p.Ancestors().OfType<JProperty>().Any(a => a.Name == "Extensions"))
            .Select(p => (Property: p, At: (IJsonLineInfo)p))
            .Where(c => c.At.LineNumber < e.LineNumber || (c.At.LineNumber == e.LineNumber && c.At.LinePosition <= e.LinePosition))
            .OrderBy(c => c.At.LineNumber).ThenBy(c => c.At.LinePosition)
            .Select(c => c.Property).LastOrDefault();
        return refused == null ? null : working.SelectToken(refused.Path)?.Parent as JProperty;
    }

    // The reader's message places the error in the text that was read, written on one line; the place is given again in the
    // file as the user wrote it: the token at or before the reader's position, found again in the file by its path.
    private static string InTheFile(JsonException e, JToken original, string read)
    {
        var (line, position) = e switch
        {
            JsonSerializationException s => (s.LineNumber, s.LinePosition),
            JsonReaderException r => (r.LineNumber, r.LinePosition),
            _ => (0, 0),
        };
        var message = ReaderPlace().Replace(e.Message, "");
        if (line <= 0) return message;
        var parsed = JToken.Parse(read, new JsonLoadSettings { LineInfoHandling = LineInfoHandling.Load });
        var near = (parsed as JContainer)?.Descendants()
            .LastOrDefault(t => t is IJsonLineInfo at && at.HasLineInfo() && (at.LineNumber < line || (at.LineNumber == line && at.LinePosition <= position)));
        if (near == null || original.SelectToken(near.Path) is not IJsonLineInfo inFile || !inFile.HasLineInfo()) return message;
        return $"{message} Path '{near.Path}', line {inFile.LineNumber}, position {inFile.LinePosition}.";
    }

    [GeneratedRegex(@"Could not find member '(.*?)' on object of type '", RegexOptions.CultureInvariant)]
    private static partial Regex MemberNotFound();

    [GeneratedRegex(@"\s*Path '(?:[^'\\]|\\.)*', line \d+, position \d+\.$", RegexOptions.CultureInvariant)]
    private static partial Regex ReaderPlace();
}
