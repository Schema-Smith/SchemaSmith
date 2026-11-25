// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SchemaTongs.IntegrationTests;

/// <summary>
/// Token replacement doubles a quote in the value only where the token directly follows a quote ('{{SchemaName}}'), so a
/// token anywhere else inside a string literal would break the script for a tenant whose name has a quote in it. Read over
/// the whole file, so a literal that runs across lines counts, and comments are left out.
/// </summary>
internal static class SchemaTemplateLiterals
{
    private const string Token = "{{SchemaName}}";
    private static readonly Regex CommentOrLiteral = new(@"(?<comment>--[^\r\n]*|/\*[\s\S]*?\*/)|N?(?<literal>'(?:[^']|'')*')");

    public static List<string> TokensNotEscapedWhenReplaced(string templatePath) =>
        Directory.GetFiles(templatePath, "*.sql", SearchOption.AllDirectories)
            .SelectMany(file => UnescapedInLiterals(File.ReadAllText(file)).Select(line => $"{Path.GetFileName(file)}:{line}"))
            .ToList();

    private static IEnumerable<int> UnescapedInLiterals(string sql)
    {
        foreach (Match m in CommentOrLiteral.Matches(sql))
        {
            if (!m.Groups["literal"].Success) continue;
            var literal = m.Groups["literal"];
            for (var at = sql.IndexOf(Token, literal.Index, literal.Length, System.StringComparison.Ordinal); at >= 0;
                 at = sql.IndexOf(Token, at + Token.Length, literal.Index + literal.Length - at - Token.Length, System.StringComparison.Ordinal))
                if (sql[at - 1] != '\'')
                    yield return sql[..at].Count(c => c == '\n') + 1;
        }
    }
}
