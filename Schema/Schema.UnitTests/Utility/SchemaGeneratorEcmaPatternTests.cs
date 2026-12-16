// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

// The schemas the tools write into a package are read by JSON Schema validators and editors, which compile "pattern"
// as an ECMA-262 regular expression, most of them in unicode mode (Ajv does). Unicode mode refuses an escape that
// non-unicode mode lets through, such as "\ " (an escaped space, which .NET's Regex.Escape writes), and a validator
// that meets one refuses the whole schema. .NET cannot compile an ECMA-262 unicode-mode expression, so these tests read
// each escape against the unicode-mode grammar instead.
public class SchemaGeneratorEcmaPatternTests
{
    private static readonly Platform[] Platforms = [Platform.SqlServer, Platform.PostgreSQL, Platform.MySQL, Platform.MariaDb];

    [Test]
    public void ACaseFoldedValueWithASpace_IsWrittenWithAPlainSpace()
    {
        var pattern = SchemaGenerator.DeclaredPatternForTest("NO ACTION|CASCADE", true);

        Assert.Multiple(() =>
        {
            Assert.That(pattern, Does.Not.Contain(@"\ "), "an escaped space is refused in ECMA-262 unicode mode");
            Assert.That(pattern, Does.Contain("[Nn][Oo] [Aa]"));
            Assert.That(InvalidUnicodeModeEscape(pattern), Is.Null);
        });
    }

    [Test]
    public void EveryPatternTheToolsWrite_UsesOnlyEscapesUnicodeModeAccepts()
    {
        var bad = new List<string>();
        foreach (var platform in Platforms)
        foreach (var file in RepositoryHelper.GetSchemaFileNames(platform).Concat(RepositoryHelper.GetSettingsSchemaFileNames(platform)))
        {
            var schema = SchemaGenerator.GenerateSchema(RepositoryHelper.GetTypeForSchemaFile(file, platform),
                RepositoryHelper.PlatformElementResolver(platform), platform);
            foreach (var pattern in schema.Descendants().OfType<JProperty>().Where(p => p.Name == "pattern" && p.Value.Type == JTokenType.String)
                         .Select(p => p.Value.ToString()).Distinct())
            {
                var escape = InvalidUnicodeModeEscape(pattern);
                if (escape != null) bad.Add($"{file}: escape {escape} in {pattern}");
            }
        }

        Assert.That(bad, Is.Empty, "patterns with an escape ECMA-262 unicode mode refuses");
    }

    [TestCase(@"a\ b", @"\ ")]
    [TestCase(@"a\#b", @"\#")]
    [TestCase(@"a\-b", @"\-")]
    [TestCase(@"^(?:[Aa]\.[Bb]|\/|\$)$", null)]
    [TestCase(@"[a\-z]\dé\x41\p{L}", null)]
    public void TheEscapeCheckItself(string pattern, string expected)
    {
        Assert.That(InvalidUnicodeModeEscape(pattern), Is.EqualTo(expected));
    }

    // The first escape in pattern that ECMA-262 unicode mode refuses, as written ("\ "), or null when there is none.
    // Accepted: a syntax character or "/" escaped; the control, class and boundary escapes; \cX, \0, back-references,
    // \k<name>, \p{...} and \P{...}, \xHH and \uHHHH or \u{...}; and "\-" inside a character class.
    internal static string InvalidUnicodeModeEscape(string pattern)
    {
        const string syntax = @"^$\.*+?()[]{}|/";
        const string single = "fnrtvdDsSwWbB0123456789";
        var inClass = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\')
            {
                if (i + 1 >= pattern.Length) return @"\";
                var n = pattern[++i];
                var ok = syntax.Contains(n) || single.Contains(n) || (n == '-' && inClass)
                         || (n == 'c' && i + 1 < pattern.Length && char.IsAsciiLetter(pattern[i + 1]))
                         || (n == 'x' && i + 2 < pattern.Length && char.IsAsciiHexDigit(pattern[i + 1]) && char.IsAsciiHexDigit(pattern[i + 2]))
                         || (n == 'u' && i + 1 < pattern.Length && (pattern[i + 1] == '{' || char.IsAsciiHexDigit(pattern[i + 1])))
                         || ((n == 'p' || n == 'P') && i + 1 < pattern.Length && pattern[i + 1] == '{')
                         || (n == 'k' && i + 1 < pattern.Length && pattern[i + 1] == '<');
                if (!ok) return "\\" + n;
                continue;
            }
            if (c == '[' && !inClass) inClass = true;
            else if (c == ']' && inClass) inClass = false;
        }
        return null;
    }
}
