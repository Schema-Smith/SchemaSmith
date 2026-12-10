// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Schema.Capabilities;

namespace Schema.UnitTests.Scripts;

/// <summary>
/// Mechanical guards over the shipped PostgreSQL scripts.
/// </summary>
[TestFixture]
public class PostgreSqlScriptGuardTests
{
    /// <summary>
    /// A preview prints the script a quench would run, leaving out the change rows the script records, since a preview does
    /// not write them. ExecuteOrDebug finds a row by its ending: the generated INSERT INTO "SchemaSmith"."ChangeAudit" must
    /// end in a quoted value. A row whose last value can be NULL (a Detail or Mode written last) was printed in a preview as
    /// a statement the run would execute. Name a nullable column before a quoted one instead.
    /// </summary>
    [Test]
    public void EveryGeneratedChangeRow_EndsInAQuotedValue()
    {
        var offenders = new List<string>();
        var rows = 0;
        foreach (var (name, sql) in Scripts())
        {
            foreach (Match start in Regex.Matches(sql, "'INSERT INTO \"SchemaSmith\"\\.\"ChangeAudit\""))
            {
                var end = sql.IndexOf(");'", start.Index, StringComparison.Ordinal);
                if (end < 0) continue;
                rows++;
                var row = sql[start.Index..end];
                if (!row.EndsWith("''", StringComparison.Ordinal))
                    offenders.Add($"{name}, line {sql[..start.Index].Count(c => c == '\n') + 1}: ...{Regex.Replace(row[Math.Max(0, row.Length - 80)..], @"\s+", " ")});");
            }
        }

        Assert.That(rows, Is.GreaterThan(50), "too few generated change rows found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A generated change row does not end in a quoted value, so a preview prints it as a statement the run would execute. "
            + "Name the nullable column before a quoted one:\n  " + string.Join("\n  ", offenders));
    }

    private static IEnumerable<(string Name, string Sql)> Scripts()
    {
        var asm = typeof(Capability).Assembly;
        foreach (var resource in asm.GetManifestResourceNames()
                     .Where(n => n.Contains(".PostgreSQL.", StringComparison.Ordinal))
                     .Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = asm.GetManifestResourceStream(resource);
            if (stream == null) continue;
            using var reader = new StreamReader(stream);
            yield return (resource, reader.ReadToEnd());
        }
    }
}
