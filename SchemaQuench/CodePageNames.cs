// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace SchemaQuench;

/// <summary>
/// SQL Server keeps a name in the code page of the database's collation unless the collation is UTF-8: a letter the page
/// lacks is stored as '?', and one it maps is stored as a look-alike (a dotless i as i). This finds the declared names that
/// the target database would store changed, so the deploy can say so; it changes nothing that is deployed. The server does
/// the conversion itself, so what is reported is what the database stores.
/// </summary>
public static class CodePageNames
{
    private const int RowsPerList = 1000;

    /// <summary>The product's name and every name in the tables' model: schemas, tables, columns, keys, indexes and the rest.</summary>
    public static IReadOnlyList<string> DeclaredNames(string productName, string tableSchemaJson)
    {
        var names = new List<string> { productName };
        if (!string.IsNullOrWhiteSpace(tableSchemaJson))
            foreach (var property in JToken.Parse(tableSchemaJson).SelectTokens("$..*").OfType<JValue>().Select(v => v.Parent).OfType<JProperty>())
                if (property.Name is "Name" or "Schema" && property.Value.Type == JTokenType.String)
                    names.Add(Unbracketed((string)property.Value));
        return names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>A name of ASCII letters alone is the same in every code page; only the others are sent to the server.</summary>
    public static IReadOnlyList<string> NeedingCheck(IEnumerable<string> names) =>
        names.Where(n => n.Any(c => c > 127)).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Each name and what the target database stores it as, for the names it stores changed. Run in the target database, whose
    /// default collation a literal takes; the comparison is binary, so a look-alike counts as changed.
    /// </summary>
    public static string Query(string database, IReadOnlyList<string> names)
    {
        var lists = names.Chunk(RowsPerList).Select(chunk =>
            "SELECT d.v, CAST(CAST(d.v AS VARCHAR(256)) AS NVARCHAR(256)) FROM (VALUES "
            + string.Join(", ", chunk.Select(n => $"(N'{n.Replace("'", "''")}')"))
            + ") d(v) WHERE CAST(CAST(d.v AS VARCHAR(256)) AS NVARCHAR(256)) <> d.v COLLATE Latin1_General_BIN2");
        var statement = string.Join(" UNION ALL ", lists);
        return $"EXEC [{database.Replace("]", "]]")}].sys.sp_executesql N'{statement.Replace("'", "''")}'";
    }

    /// <summary>One line per stored form: the declared name and what it becomes, or every declared name that becomes it.</summary>
    public static IReadOnlyList<string> Warnings(IEnumerable<(string Declared, string Stored)> folded) =>
        folded.GroupBy(f => f.Stored, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var declared = g.Select(f => f.Declared).Distinct(StringComparer.Ordinal).Select(d => $"'{d}'").ToList();
                const string remedy = "deploy to a database with a UTF-8 collation (SQL Server 2019 and later).";
                if (declared.Count == 1)
                    return $"Declared name {declared[0]} is stored as '{g.Key}' in this database's code page. Rename it, or {remedy}";
                var list = string.Join(", ", declared.Take(declared.Count - 1)) + " and " + declared[^1];
                return $"Declared names {list} are {(declared.Count == 2 ? "both" : "all")} stored as '{g.Key}' in this database's code page. Rename them, or {remedy}";
            })
            .ToList();

    private static string Unbracketed(string name) =>
        name.Length > 1 && name[0] == '[' && name[^1] == ']' ? name[1..^1].Replace("]]", "]") : name;
}
