// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace SchemaQuench.UnitTests;

/// <summary>
/// A regex fixes its case rules when it is built, so a static one built while the host's culture is Turkish stays wrong
/// for the life of the process, and a test that changes the thread culture later cannot see it. This reads every static
/// Regex field as built and requires CultureInvariant wherever it ignores case, however its options were written.
/// </summary>
[TestFixture]
public class StaticRegexCultureTests
{
    [Test]
    public void EveryStaticCaseInsensitiveRegex_IsCultureInvariant()
    {
        var (checkedCount, offenders) = StaticRegexCensus.Read(typeof(global::SchemaQuench.SchemaBoundDependents).Assembly);

        Assert.That(checkedCount, Is.GreaterThan(0), "found no static regexes to check");
        Assert.That(offenders, Is.Empty, "static case-insensitive regexes without RegexOptions.CultureInvariant:\n" + string.Join("\n", offenders));
    }
}

internal static class StaticRegexCensus
{
    internal static (int Checked, List<string> Offenders) Read(Assembly assembly)
    {
        var offenders = new List<string>();
        var count = 0;
        Type[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }

        foreach (var type in types.Where(t => !t.ContainsGenericParameters))
        foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                     .Where(f => f.FieldType == typeof(Regex)))
        {
            if (field.GetValue(null) is not Regex regex) continue;
            count++;
            var ignoresCase = regex.Options.HasFlag(RegexOptions.IgnoreCase) || regex.ToString().Contains("(?i", StringComparison.Ordinal);
            if (ignoresCase && !regex.Options.HasFlag(RegexOptions.CultureInvariant))
                offenders.Add($"{type.FullName}.{field.Name}: {regex}");
        }
        return (count, offenders);
    }
}
