// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// Two declarations of one object that both apply to a target. Whichever deploys second fails or replaces the first, and
/// by then the target has changed, so they are looked for before the first change. A package's names decide which pairs
/// are worth a question; the target decides whether two spellings are one name, and whether both gates are true.
/// </summary>
internal static class DuplicateDeclarations
{
    /// <summary>
    /// Sets of declarations of one kind, in one owner, whose names some server could read as one. Broad on purpose: a set
    /// costs a few scalar queries, a name missed here costs the refusal.
    /// </summary>
    public static List<List<DeclaredObject>> Candidates(IEnumerable<DeclaredObject> declared, Platform platform) =>
        declared.GroupBy(d => d.Owner, ReferenceEqualityComparer.Instance)
            .SelectMany(owner => owner.GroupBy(d => (d.Kind, Schema: BroadKey(d.Schema, platform), Name: BroadKey(d.Name, platform))))
            .Where(g => g.Count() > 1)
            .Select(g => g.ToList())
            .ToList();

    internal static string BroadKey(string name, Platform platform)
    {
        if (string.IsNullOrEmpty(name)) return "";
        // PostgreSQL creates every name quoted, so only the cut at 63 bytes makes two of them one.
        if (platform == Platform.PostgreSQL) return Convert.ToHexString(Encoding.UTF8.GetBytes(PostgreSqlStoredNames.Of(name)));
        var plain = name.TrimEnd().Replace('ı', 'i');
        return Convert.ToHexString(CultureInfo.InvariantCulture.CompareInfo
            .GetSortKey(plain, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth).KeyData);
    }

    /// <summary>
    /// One message for each object declared more than once on this target. A gate that cannot be evaluated leaves its
    /// declaration out: what it reads may not exist until the deploy has run its first scripts, and the deploy evaluates
    /// it itself.
    /// </summary>
    public static List<string> Messages(IDbCommand command, Platform platform, int serverVersion, IEnumerable<List<DeclaredObject>> candidates, Func<string, string> resolveTokens)
    {
        var gates = new Dictionary<(string, bool), bool>();
        var messages = new List<string>();
        foreach (var candidate in candidates)
        {
            var applying = candidate.Where(d => d.Gates.All(g => Applies(g, NullLeavesItOut(platform, d.Kind)))).ToList();
            while (applying.Count > 0)
            {
                var first = applying[0];
                var same = applying.Where(d => ReferenceEquals(d, first)
                                               || (AreOneName(command, platform, serverVersion, PackageDeclarations.Table, first.Schema, d.Schema)
                                                   && AreOneName(command, platform, serverVersion, first.Kind, first.Name, d.Name))).ToList();
                if (same.Count > 1) messages.Add(Describe(same));
                applying.RemoveAll(d => same.Any(s => ReferenceEquals(s, d)));
            }
        }
        return messages;

        bool Applies(string gate, bool nullLeavesItOut)
        {
            if (gates.TryGetValue((gate, nullLeavesItOut), out var known)) return known;
            bool applies;
            try
            {
                applies = GateApplies(command, resolveTokens(gate), nullLeavesItOut);
            }
            catch (DbException)
            {
                applies = false;
            }
            return gates[(gate, nullLeavesItOut)] = applies;
        }
    }

    // Each step evaluates a gate its own way, and they differ on one that is NULL: a MySQL or MariaDB event and a MariaDB
    // sequence are left out by it, every other declaration is filtered out by NOT (gate), which a NULL does not satisfy.
    private static bool NullLeavesItOut(Platform platform, string kind) =>
        kind == PackageDeclarations.Event || (kind == PackageDeclarations.Sequence && platform == Platform.MariaDb);

    private static bool GateApplies(IDbCommand command, string gate, bool nullLeavesItOut)
    {
        command.Parameters?.Clear();
        command.CommandText = nullLeavesItOut
            ? $"SELECT CASE WHEN ({gate}) THEN 1 ELSE 0 END"
            : $"SELECT CASE WHEN NOT ({Regex.Replace(gate, @"^\s*SELECT\s+", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)}) THEN 0 ELSE 1 END";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>Whether this server, in this database, takes two names of <paramref name="kind"/> as one.</summary>
    internal static bool AreOneName(IDbCommand command, Platform platform, int serverVersion, string kind, string first, string second)
    {
        if (string.Equals(first ?? "", second ?? "", StringComparison.Ordinal)) return true;
        command.Parameters?.Clear();
        command.CommandText = Question(platform, serverVersion, kind, first, second);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    private static string Question(Platform platform, int serverVersion, string kind, string first, string second)
    {
        switch (platform.GetBasePlatform())
        {
            // The catalog's collation, which in a contained database is not the database's. The clause arrived in 2012.
            case Platform.SqlServer:
                return $"SELECT CASE WHEN N'{Quoted(first)}' = N'{Quoted(second)}' COLLATE {(serverVersion >= 11 ? "CATALOG_DEFAULT" : "DATABASE_DEFAULT")} THEN 1 ELSE 0 END";
            case Platform.PostgreSQL:
                return $"SELECT CASE WHEN '{Quoted(first)}'::name = '{Quoted(second)}'::name THEN 1 ELSE 0 END";
        }

        static string Text(string name) => $"CONVERT('{Quoted((name ?? "").Replace("\\", "\\\\"))}' USING utf8mb4)";
        // Events, and foreign keys from MySQL 8.0, are looked up without regard to accents either; no other name is.
        if (kind == PackageDeclarations.Event || (kind == PackageDeclarations.ForeignKey && platform == Platform.MySQL && serverVersion >= 800))
            return $"SELECT CASE WHEN {Text(first)} = {Text(second)} COLLATE utf8mb4_general_ci THEN 1 ELSE 0 END";
        var sameButForCase = $"LOWER({Text(first)}) = LOWER({Text(second)}) COLLATE utf8mb4_bin";
        return kind is PackageDeclarations.Table or PackageDeclarations.Sequence
            ? $"SELECT CASE WHEN @@lower_case_table_names <> 0 AND {sameButForCase} THEN 1 ELSE 0 END"
            : $"SELECT CASE WHEN {sameButForCase} THEN 1 ELSE 0 END";
    }

    /// <summary>
    /// Trigger scripts whose names differ only in case, on a server that drops one trigger for the other's script: MariaDB with
    /// lower_case_table_names 1 or 2, and MySQL 8.0 and later at any setting. MySQL 5.7 keeps both.
    /// </summary>
    public static List<string> TriggersOneWillLose(IDbCommand command, Platform platform, int serverVersion, IEnumerable<SqlScript> scripts, Func<SqlScript, string> file)
    {
        var pairs = scripts.Where(s => !s.CanCallItselfOff)
            .Select(s => (File: file(s), Module: ModuleScriptIdentity.Parse(s.Batches, platform)))
            .Where(s => s.Module is { Kind: ModuleKind.Trigger })
            .Select(s => (s.File, s.Module.Name))
            .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count() > 1)
            .ToList();
        if (pairs.Count == 0 || (platform == Platform.MySQL ? serverVersion < 800 : KeepsTableNamesApart(command))) return [];
        return pairs.Select(p => $"trigger names {string.Join(" and ", p.Select(s => $"'{s.Name}' ({s.File})"))} differ only in case").ToList();
    }

    private static bool KeepsTableNamesApart(IDbCommand command)
    {
        command.Parameters?.Clear();
        command.CommandText = "SELECT @@lower_case_table_names";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0;
    }

    private static string Quoted(string text) => (text ?? "").Replace("'", "''");

    private static string Describe(List<DeclaredObject> same)
    {
        var first = same[0];
        var names = same.Select(Label).Distinct(StringComparer.Ordinal).ToList();
        var on = first.OwnerLabel == null ? "" : $" of {first.OwnerLabel}";
        var one = names.Count > 1 ? ", which this server reads as one name," : "";
        var where = same.Select(d => (d.File ?? "no file")
                                     + (d.Gates.Count == 0 ? "" : $" (its ShouldApplyExpression is true here: {string.Join(" AND ", d.Gates)})"));
        return $"{first.Kind} {string.Join(" and ", names.Select(n => $"'{n}'"))}{on}{one} is declared {same.Count} times: {string.Join(", ", where)}";
    }

    private static string Label(DeclaredObject d) => d.Name.Length == 0 ? "(one per table)" : string.IsNullOrEmpty(d.Schema) ? d.Name : $"{d.Schema}.{d.Name}";
}
