// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Schema.Utility;

/// <summary>
/// What a content file has to hold before any of it is delivered. The engines read another shape as no rows, or as a row
/// of NULLs, each in its own way and without an error, and a deleting delivery then emptied the table.
/// </summary>
internal static class DeliveredContent
{
    private const string JsonRule = "a Json content file is an array of objects, one for each row. A table without rows is written as [].";
    private const string XmlRule = "an Xml content file has the root <rows>, without a namespace, and in it only <row> elements that hold <c n=\"column\"> elements. " +
                                   "A table without rows is written as <rows></rows>.";

    /// <summary>What is wrong with the content's shape, to follow the file's name in a sentence; null when it is a list of rows.</summary>
    internal static string ShapeProblem(string content, bool isXml)
    {
        var text = (content ?? "").TrimStart('\uFEFF').Trim();
        var found = text.Length == 0 ? "is empty" : isXml ? XmlProblem(text) : JsonProblem(text);
        return found == null ? null : $"{found}; {(isXml ? XmlRule : JsonRule)}";
    }

    private static string JsonProblem(string text)
    {
        if (text[0] == '<') return "holds Xml, and its ContentEncoding is Json";
        try
        {
            using var document = JsonDocument.Parse(JsonText.EscapeLoneSurrogates(text), new JsonDocumentOptions { MaxDepth = 1000 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                return root.ValueKind switch
                {
                    JsonValueKind.Object => "holds one Json object",
                    JsonValueKind.Null => "holds null",
                    _ => "holds a single value",
                };
            var row = 0;
            foreach (var element in root.EnumerateArray())
            {
                row++;
                if (element.ValueKind != JsonValueKind.Object) return $"holds, in row {row}, a value that is not an object";
            }
            return null;
        }
        catch (JsonException e)
        {
            return $"holds text that is not valid Json (line {e.LineNumber + 1})";
        }
    }

    private static string XmlProblem(string text)
    {
        if (text[0] is '[' or '{') return "holds Json, and its ContentEncoding is Xml";
        XElement root;
        try
        {
            root = XDocument.Load(new StringReader(text), LoadOptions.PreserveWhitespace).Root;
        }
        catch (XmlException e)
        {
            return $"holds text that is not valid Xml (line {e.LineNumber})";
        }
        if (root!.Name.LocalName != "rows") return $"has the root element <{root.Name.LocalName}>";
        if (root.DescendantsAndSelf().Any(e => e.Name.Namespace != XNamespace.None)) return "has a namespace";
        if (HasText(root)) return "has text outside a <row>";
        var row = 0;
        foreach (var element in root.Elements())
        {
            if (element.Name.LocalName != "row") return $"has the element <{element.Name.LocalName}> in <rows>";
            row++;
            if (HasText(element) || element.Elements().Any(c => c.Name.LocalName != "c" || string.IsNullOrEmpty((string)c.Attribute("n")) || c.HasElements))
                return $"holds, in row {row}, something other than <c n=\"column\">";
        }
        return null;
    }

    private static bool HasText(XElement element) => element.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value));
}
