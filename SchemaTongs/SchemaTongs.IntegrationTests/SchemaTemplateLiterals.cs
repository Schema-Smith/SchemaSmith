// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SchemaTongs.IntegrationTests;

/// <summary>
/// Token replacement doubles a quote in the value only where the token directly follows a quote ('{{SchemaName}}'), so a
/// token anywhere else inside a string literal would break the script for a tenant whose name has a quote in it.
/// </summary>
internal static class SchemaTemplateLiterals
{
    private const string Token = "{{SchemaName}}";

    public static List<string> TokensNotEscapedWhenReplaced(string templatePath) =>
        Directory.GetFiles(templatePath, "*.sql", SearchOption.AllDirectories)
            .SelectMany(file => File.ReadAllLines(file).Select((line, i) => (file, line, i)))
            .Where(l => UnescapedInLiteral(l.line))
            .Select(l => $"{Path.GetFileName(l.file)}:{l.i + 1}: {l.line.Trim()}")
            .ToList();

    private static bool UnescapedInLiteral(string line)
    {
        var inLiteral = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\'')
            {
                inLiteral = !inLiteral;
                continue;
            }
            if (inLiteral && string.CompareOrdinal(line, i, Token, 0, Token.Length) == 0 && line[i - 1] != '\'')
                return true;
        }
        return false;
    }
}
