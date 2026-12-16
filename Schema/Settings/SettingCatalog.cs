// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Schema.Domain;
using Schema.Domain.Settings;

namespace Schema.Settings;

/// <summary>
/// What one setting takes on the versions it has: <see cref="Type"/> as the engine names it (PostgreSQL
/// <c>integer</c>, <c>enum</c>; MariaDB <c>bigint unsigned</c>; null where the engine publishes none), the
/// <see cref="Unit"/> its numbers are in, a <see cref="Min"/> and <see cref="Max"/>, the allowed <see cref="Values"/>, and
/// whether a change needs a restart (null where the engine does not say).
/// </summary>
public sealed record SettingDomain(
    [property: JsonProperty("versions")] IReadOnlyList<string> Versions,
    [property: JsonProperty("type")] string Type,
    [property: JsonProperty("unit")] string Unit,
    [property: JsonProperty("min")] string Min,
    [property: JsonProperty("max")] string Max,
    [property: JsonProperty("values")] IReadOnlyList<string> Values,
    [property: JsonProperty("restart")] bool? Restart);

/// <summary>One setting, with a domain for each run of versions it is the same on.</summary>
public sealed record SettingCatalogEntry(
    [property: JsonProperty("name")] string Name,
    [property: JsonProperty("domains")] IReadOnlyList<SettingDomain> Domains)
{
    /// <summary>The domain on that version, or null when the version does not have the setting.</summary>
    public SettingDomain On(string version) => Domains.FirstOrDefault(d => d.Versions.Contains(version));

    public IEnumerable<string> Versions => Domains.SelectMany(d => d.Versions);
}

/// <summary>
/// Every server and database setting each engine has, on each supported version, with what it takes: read from the engines
/// themselves (<c>pg_settings</c>, <c>performance_schema.variables_info</c>, <c>information_schema.SYSTEM_VARIABLES</c>,
/// <c>sys.configurations</c>) by <c>scripts/settings-catalog/capture.py</c>, so a settings file can be checked and a name
/// suggested with no server. The kinds are those of <c>ServerSettings.json</c> and <c>DatabaseSettings.json</c>;
/// SQL Server trace flags are not listed, as no catalog names them.
/// </summary>
public static class SettingCatalog
{
    private sealed record KindFile(
        [property: JsonProperty("scope")] string Scope,
        [property: JsonProperty("kind")] string Kind,
        [property: JsonProperty("settings")] List<SettingCatalogEntry> Entries);

    private sealed record EngineFile(
        [property: JsonProperty("engine")] string Engine,
        [property: JsonProperty("versions")] List<string> Captured,
        [property: JsonProperty("exact")] Dictionary<string, string> Exact,
        [property: JsonProperty("kinds")] List<KindFile> Kinds);

    private static readonly ConcurrentDictionary<string, EngineFile> Files = new();

    private static string FileFor(Platform platform) => platform switch
    {
        Platform.MariaDb => "mariadb",
        _ => platform.GetBasePlatform() switch
        {
            Platform.SqlServer => "sqlserver",
            Platform.PostgreSQL => "postgresql",
            Platform.MySQL => "mysql",
            _ => throw new ArgumentException($"No settings catalog for {platform}.", nameof(platform))
        }
    };

    private static EngineFile Load(Platform platform) => Files.GetOrAdd(FileFor(platform), name =>
    {
        using var stream = typeof(SettingCatalog).Assembly.GetManifestResourceStream($"Schema.Settings.Catalog.{name}.json")
                           ?? throw new InvalidOperationException($"The {name} settings catalog is not in the assembly.");
        using var reader = new StreamReader(stream);
        return JsonConvert.DeserializeObject<EngineFile>(reader.ReadToEnd());
    });

    /// <summary>The versions the catalog was captured from: majors on SQL Server (10 for 2008 R2) and PostgreSQL, major.minor on MariaDB.</summary>
    public static IReadOnlyList<string> Versions(Platform platform) => Load(platform).Captured;

    /// <summary>The exact server a version was captured from (PostgreSQL 18.6, MySQL 8.0.44), or null.</summary>
    public static string CapturedFrom(Platform platform, string version) => Load(platform).Exact?.GetValueOrDefault(version);

    /// <summary>
    /// The catalog's version for a server as <c>TargetVersionDetector</c> compares it (the major on SQL Server and PostgreSQL,
    /// major * 100 + minor on MySQL and MariaDB); null when the catalog has no capture for it.
    /// </summary>
    public static string VersionKey(Platform platform, int serverComparable)
    {
        var versions = Versions(platform);
        var key = platform.GetBasePlatform() == Platform.MySQL
            ? new[] { $"{serverComparable / 100}.{serverComparable % 100}", $"{serverComparable / 100}" }.FirstOrDefault(versions.Contains)
            : serverComparable.ToString(CultureInfo.InvariantCulture);
        return key != null && versions.Contains(key) ? key : null;
    }

    public static IReadOnlyList<SettingCatalogEntry> Settings(Platform platform, SettingScope scope, string kind) =>
        Load(platform).Kinds.FirstOrDefault(k => k.Scope == scope.ToString() && string.Equals(k.Kind, kind, StringComparison.OrdinalIgnoreCase))?.Entries
        ?? (IReadOnlyList<SettingCatalogEntry>)[];

    public static SettingCatalogEntry Find(Platform platform, SettingScope scope, string kind, string name) =>
        Settings(platform, scope, kind).FirstOrDefault(s => string.Equals(s.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The names closest to one the catalog does not have, nearest first.</summary>
    public static IReadOnlyList<string> Suggest(Platform platform, SettingScope scope, string kind, string name, int count = 3)
    {
        var wanted = (name ?? "").Trim().ToLowerInvariant();
        return Settings(platform, scope, kind)
            .Select(s => (s.Name, Distance: EditDistance(wanted, s.Name.ToLowerInvariant())))
            .Where(s => s.Distance <= Math.Max(2, wanted.Length / 3))
            .OrderBy(s => s.Distance).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Take(count).Select(s => s.Name).ToList();
    }

    /// <summary>
    /// Why the value is not one the setting takes, or null when it is, or when the catalog cannot tell: a name it does not
    /// have, a value it cannot read as a number, a version it was not captured from. With no version, a value any captured
    /// version takes passes.
    /// </summary>
    public static string Check(Platform platform, SettingScope scope, string kind, string name, string value, string version = null)
    {
        var entry = Find(platform, scope, kind, name);
        if (entry == null || value == null) return null;
        var domains = (version == null ? entry.Domains : DomainOn(platform, entry, version) is { } d ? [d] : [])
            .Where(Publishes).ToList();
        if (domains.Count == 0) return null;
        var reasons = domains.Select(d => Refusal(d, value)).ToList();
        return reasons.Any(r => r == null) ? null : $"{entry.Name} = {value}: {reasons[^1]}";
    }

    private static bool Publishes(SettingDomain d) => d.Values is { Count: > 0 } || d.Min != null || d.Max != null;

    // MySQL 5.7 publishes no ranges, and sending max_connections = 0 there left the server at 1. Where a version has the
    // setting but no range, the range every later version agrees on is used; where they differ, the value is not checked.
    private static SettingDomain DomainOn(Platform platform, SettingCatalogEntry entry, string version)
    {
        var own = entry.On(version);
        if (own == null || Publishes(own)) return own;
        var later = Versions(platform).SkipWhile(v => v != version).Skip(1)
            .Select(entry.On).Where(d => d != null && Publishes(d)).ToList();
        if (later.Count == 0) return own;
        var first = later[0];
        return later.All(d => d.Min == first.Min && d.Max == first.Max && d.Unit == first.Unit
                              && (d.Values ?? []).SequenceEqual(first.Values ?? [], StringComparer.OrdinalIgnoreCase))
            ? first
            : own;
    }

    // For a script a package runs on every deploy: a value no captured version takes would fail there, every time.
    internal static void RefuseOutOfRange(Platform platform, SettingScope scope, string kind, string name, string value)
    {
        if (Check(platform, scope, kind, name, value) is { } reason) throw new SettingValueException(reason);
    }

    private static string Refusal(SettingDomain domain, string value)
    {
        var v = value.Trim().Trim('\'');
        if (domain.Values is { Count: > 0 } allowed)
        {
            // A MySQL SET-type variable takes a comma-separated list of its words.
            var parts = string.Equals(domain.Type, "set", StringComparison.OrdinalIgnoreCase) ? v.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0) : [v];
            var bad = parts.FirstOrDefault(p => !allowed.Contains(p, StringComparer.OrdinalIgnoreCase) && !IsBooleanSpelling(domain, p));
            return bad == null ? null : $"'{bad}' is not one of {string.Join(", ", allowed)}";
        }
        if (domain.Min == null && domain.Max == null) return null;
        if (!TryNumber(v, domain.Unit, out var number)) return null;
        if (domain.Min != null && TryNumber(domain.Min, null, out var min) && number < min) return $"below the minimum {domain.Min}{Unit(domain)}";
        if (domain.Max != null && TryNumber(domain.Max, null, out var max) && number > max) return $"above the maximum {domain.Max}{Unit(domain)}";
        return null;
    }

    private static string Unit(SettingDomain domain) => domain.Unit == null ? "" : $" ({domain.Unit})";

    // A setting whose words include on and off takes the engine's other boolean spellings too: MariaDB TRUE, FALSE, 0 and 1
    // for a boolean variable; PostgreSQL true, false, yes, no, 1, 0 and their unique prefixes for an enum such as
    // synchronous_commit.
    private static readonly HashSet<string> BooleanSpellings = new(StringComparer.OrdinalIgnoreCase)
        { "on", "off", "true", "false", "yes", "no", "1", "0", "t", "tr", "tru", "f", "fa", "fal", "fals", "y", "ye", "n" };

    private static bool IsBooleanSpelling(SettingDomain domain, string value) =>
        domain.Values.Contains("ON", StringComparer.OrdinalIgnoreCase) && domain.Values.Contains("OFF", StringComparer.OrdinalIgnoreCase)
        && BooleanSpellings.Contains(value);

    // A PostgreSQL value may carry its own unit (64MB, 30s), which is converted to the setting's.
    private static bool TryNumber(string text, string unit, out decimal number)
    {
        number = 0;
        var t = text.Trim();
        var split = t.Length;
        while (split > 0 && char.IsLetter(t[split - 1])) split--;
        var suffix = t[split..].Trim();
        if (!decimal.TryParse(t[..split].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return false;
        if (suffix.Length == 0) return true;
        if (unit == null) return false;
        var given = UnitFactor(suffix);
        var wanted = UnitFactor(unit.TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9'));
        if (given == null || wanted == null || given.Value.Memory != wanted.Value.Memory) return false;
        var multiple = decimal.TryParse(new string(unit.TakeWhile(char.IsDigit).ToArray()), out var m) ? m : 1;
        number = number * given.Value.Factor / (wanted.Value.Factor * multiple);
        return true;
    }

    private static (bool Memory, decimal Factor)? UnitFactor(string unit) => unit switch
    {
        "B" => (true, 1m),
        "kB" => (true, 1024m),
        "MB" => (true, 1024m * 1024),
        "GB" => (true, 1024m * 1024 * 1024),
        "TB" => (true, 1024m * 1024 * 1024 * 1024),
        "us" => (false, 0.001m),
        "ms" => (false, 1m),
        "s" => (false, 1000m),
        "min" => (false, 60_000m),
        "h" => (false, 3_600_000m),
        "d" => (false, 86_400_000m),
        _ => null
    };

    private static int EditDistance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var previous = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var current = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), previous + (a[i - 1] == b[j - 1] ? 0 : 1));
                previous = current;
            }
        }
        return row[b.Length];
    }
}
