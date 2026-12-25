// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Schema.UnitTests.Scripts;

/// <summary>
/// The longest name an engine takes must fit wherever SchemaSmith keeps one, and a name SchemaSmith makes from another
/// must not be longer than the engine takes. PostgreSQL cuts a name that is too long without an error, so two objects
/// become one there.
/// </summary>
[TestFixture]
public class NameLengthGuardTests
{
    private static readonly Assembly SchemaAsm = typeof(Schema.Utility.ForgeKindler).Assembly;

    private static readonly Regex NameColumn = new("(Schema|Table|TableName|IndexName|KeyName|ObjectName|PolicyName|SchemaName)$", RegexOptions.IgnoreCase);
    private static readonly Regex Width = new(@"^N?VARCHAR\((\d+)\)$", RegexOptions.IgnoreCase);
    private static readonly Regex MadeName = new(@"LEFT\(\s*@?\w+\s*,\s*(\d+)\s*\)\s*(?:\+|\|\||,)\s*'(_\w+)'");

    [TestCase("SqlServer", 128, 18)]
    [TestCase("PostgreSQL", 63, 17)]
    [TestCase("MySQL", 64, 15)]
    public void EveryNameTheToolKeeps_HasRoomForTheLongestTheEngineTakes(string engine, int limit, int columns)
    {
        var kept = (from resource in Resources(engine, ".json")
                    let table = JObject.Parse(resource.Text)
                    from column in table["Columns"]!
                    let name = $"{column["Name"]}".Trim('[', ']', '"', '`').Replace("_", "")
                    where NameColumn.IsMatch(name)
                    select (Place: $"{table["Name"]}.{name}", Type: $"{column["DataType"]}")).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(kept, Has.Count.GreaterThanOrEqualTo(columns), "too few columns found, so this proves little");
            Assert.That(kept.Where(c => !(Width.Match(c.Type) is { Success: true } m && Number(m.Groups[1]) >= limit)).Select(c => $"{c.Place} {c.Type}"),
                Is.Empty, $"a column that keeps a name must hold {limit} characters");
        });
    }

    [TestCase("SqlServer", 128, 3)]
    [TestCase("PostgreSQL", 63, 2)]
    [TestCase("MySQL", 64, 2)]
    public void EveryNameMadeFromAnother_FitsTheEngine(string engine, int limit, int names)
    {
        var made = (from resource in Resources(engine, ".sql")
                    from Match m in MadeName.Matches(resource.Text)
                    select (Script: resource.Name, Text: m.Value, Length: Number(m.Groups[1]) + m.Groups[2].Length)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(made, Has.Count.GreaterThanOrEqualTo(names), "too few made names found, so this proves little");
            Assert.That(made.Where(n => n.Length > limit).Select(n => $"{n.Script}: {n.Text} is up to {n.Length} characters"),
                Is.Empty, $"cut the name shorter: {engine} takes {limit}");
        });
    }

    private static int Number(Group group) => int.Parse(group.Value, CultureInfo.InvariantCulture);

    private static IEnumerable<(string Name, string Text)> Resources(string engine, string extension)
    {
        foreach (var name in SchemaAsm.GetManifestResourceNames().Where(n => n.Contains($".{engine}.", StringComparison.Ordinal) && n.EndsWith(extension, StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(SchemaAsm.GetManifestResourceStream(name)!);
            yield return (name, reader.ReadToEnd());
        }
    }
}
