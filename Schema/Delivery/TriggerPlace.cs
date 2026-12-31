// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// MySQL and MariaDB put a new trigger last among those of its table, time and event, so a script that drops a trigger and
/// creates it again would move it behind the ones that read what it sets. Its CREATE is given PRECEDES and the name of the
/// trigger that fires next, which the server follows and does not store. A CREATE that names a place itself is left alone.
/// </summary>
public sealed class TriggerPlace
{
    internal sealed record Created(string Schema, string Name, string Table, string Timing, string Event, string Place, string Other, int PlaceAt);

    private const string Token = ModuleScriptIdentity.MySqlToken;
    private static readonly Regex Create = new(
        $@"(?<!\w)CREATE\s[^;]*?\bTRIGGER\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:(?<schema>{Token})\s*\.\s*)?(?<name>{Token})\s+(?<timing>BEFORE|AFTER)\s+(?<event>INSERT|UPDATE|DELETE)(?:\s+OF\s[^;]*?)?\s+ON\s+(?:{Token}\s*\.\s*)?(?<table>{Token})\s+FOR\s+EACH\s+ROW\b(?:\s+(?<place>FOLLOWS|PRECEDES)\s+(?<other>{Token}))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Every trigger of a database, in firing order, read once for scripts that run after something else took triggers away.</summary>
    public sealed class Firing
    {
        private readonly string _database;
        private readonly ILookup<string, string> _names;

        private Firing(string database, ILookup<string, string> names) => (_database, _names) = (database, names);

        /// <param name="database">The connection's current database.</param>
        public static Firing Read(IDbCommand command, string database)
        {
            var read = new List<(string Moment, string Name)>();
            command.CommandText = "SELECT EVENT_OBJECT_TABLE, ACTION_TIMING, EVENT_MANIPULATION, TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() ORDER BY ACTION_ORDER";
            using var reader = command.ExecuteReader();
            while (reader.Read()) read.Add((Moment(reader.GetString(0), reader.GetString(1), reader.GetString(2)), reader.GetString(3)));
            return new Firing(database, read.ToLookup(r => r.Moment, r => r.Name, StringComparer.OrdinalIgnoreCase));
        }

        internal List<string> At(Created trigger) =>
            trigger.Schema == null || Same(trigger.Schema, _database) ? _names[Moment(trigger.Table, trigger.Timing, trigger.Event)].ToList() : [];

        private static string Moment(string table, string timing, string firedBy) => $"{timing} {firedBy} {table}";
    }

    /// <summary>Whether a script creates a trigger without saying which one it fires before or after.</summary>
    public static bool LeavesOneOpen(Platform platform, IReadOnlyList<string> batches) =>
        platform.GetBasePlatform() == Platform.MySQL && batches.Where(b => b.Contains("TRIGGER", StringComparison.OrdinalIgnoreCase)).SelectMany(b => CreatedIn(b)).Any(t => t.Place == null);

    // What fired after each trigger the script creates, in order, before the script ran.
    private readonly Dictionary<Created, List<string>> _later;

    private TriggerPlace(Dictionary<Created, List<string>> later) => _later = later;

    /// <summary>Read before the script first runs. Null when it replaces no trigger that another fires after.</summary>
    /// <param name="before">The order as it was before something else dropped triggers; it stands in for one that is not there now.</param>
    public static TriggerPlace Of(IDbCommand command, Platform platform, IReadOnlyList<string> batches, Firing before = null)
    {
        if (platform.GetBasePlatform() != Platform.MySQL) return null;
        var later = new Dictionary<Created, List<string>>();
        foreach (var trigger in batches.SelectMany(b => CreatedIn(b)).Where(t => t.Place == null))
        {
            var order = Order(command, trigger);
            var at = order.FindIndex(n => Same(n, trigger.Name));
            if (at < 0 && before != null)
            {
                order = before.At(trigger);
                at = order.FindIndex(n => Same(n, trigger.Name));
            }
            if (at >= 0 && at < order.Count - 1) later[trigger] = order.Skip(at + 1).ToList();
        }
        return later.Count > 0 ? new TriggerPlace(later) : null;
    }

    /// <summary>The batch to run in place of the script's own, asked for just before it runs.</summary>
    public string Batch(IDbCommand command, string batch)
    {
        var created = CreatedIn(batch);
        foreach (var trigger in Enumerable.Reverse(created))
            // One the batch creates too may be dropped by then.
            if (_later.TryGetValue(trigger, out var later) && later.Where(n => !created.Any(c => Same(c.Name, n))).FirstOrDefault(n => Order(command, trigger, n).Count > 0) is { } next)
                batch = batch.Insert(trigger.PlaceAt, $" PRECEDES `{next.Replace("`", "``")}`");
        return batch;
    }

    /// <summary>A line for each trigger the script put behind one that used to fire after it.</summary>
    public IEnumerable<string> Moved(IDbCommand command)
    {
        foreach (var (trigger, later) in _later)
        {
            var order = Order(command, trigger);
            if (order.TakeWhile(n => !Same(n, trigger.Name)).FirstOrDefault(n => later.Any(l => Same(l, n))) is { } before && order.Any(n => Same(n, trigger.Name)))
                yield return $"Trigger `{trigger.Name}` fired before `{before}` on {trigger.Table} and now fires after it. Give each trigger of the script its place with FOLLOWS or PRECEDES, after FOR EACH ROW, and deploy again.";
        }
    }

    /// <summary>A line for each trigger of a script that is not on the side of the other that its FOLLOWS or PRECEDES names.</summary>
    public static IEnumerable<string> OutOfPlace(IDbCommand command, Platform platform, IReadOnlyList<string> batches)
    {
        if (platform.GetBasePlatform() != Platform.MySQL) yield break;
        foreach (var trigger in batches.Where(b => b.Contains("FOLLOWS", StringComparison.OrdinalIgnoreCase) || b.Contains("PRECEDES", StringComparison.OrdinalIgnoreCase))
                     .SelectMany(b => CreatedIn(b)).Where(t => t.Place != null))
        {
            var order = Order(command, trigger);
            var (mine, other) = (order.FindIndex(n => Same(n, trigger.Name)), order.FindIndex(n => Same(n, trigger.Other)));
            var follows = trigger.Place == "FOLLOWS";
            if (mine < 0 || other < 0 || mine > other == follows) continue;
            yield return $"Trigger `{trigger.Name}` fires {(follows ? "before" : "after")} `{trigger.Other}`, but its script says {trigger.Place} `{trigger.Other}`. "
                         + $"Rows written to {trigger.Table} in the meantime may hold wrong values. To put it right, stop writes to the table, write {(follows ? "PRECEDES" : "FOLLOWS")} `{trigger.Name}` in the script of `{trigger.Other}`, take the {trigger.Place} out of this one and deploy. "
                         + $"Or drop `{trigger.Name}` and deploy again, and repeat until no warning is left.";
        }
    }

    // Where several statements are one batch, each trigger it creates.
    private static List<Created> CreatedIn(string batch) =>
        Create.Matches(ModuleScriptIdentity.BlankForScan(batch, keepQuotedNames: true)).Select(m =>
        {
            string Named(string group) => m.Groups[group].Success ? ModuleTrial.Bare(m.Groups[group].Value) : null;
            string Word(string group) => m.Groups[group].Success ? m.Groups[group].Value.ToUpperInvariant() : null;
            return new Created(Named("schema"), Named("name"), Named("table"), Word("timing"), Word("event"), Word("place"), Named("other"), m.Index + m.Length);
        }).ToList();

    // The triggers that fire at the same moment, in their order, or only the one that is named.
    private static List<string> Order(IDbCommand command, Created trigger, string named = null)
    {
        var order = new List<string>();
        command.CommandText = $"SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = {(trigger.Schema == null ? "DATABASE()" : Literal(trigger.Schema))} "
                              + $"AND EVENT_OBJECT_TABLE = {Literal(trigger.Table)} AND ACTION_TIMING = '{trigger.Timing}' AND EVENT_MANIPULATION = '{trigger.Event}'"
                              + (named == null ? " ORDER BY ACTION_ORDER" : $" AND TRIGGER_NAME = {Literal(named)}");
        using var reader = command.ExecuteReader();
        while (reader.Read()) order.Add(reader.GetString(0));
        return order;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Literal(string value) => $"'{value.Replace("\\", "\\\\").Replace("'", "''")}'";
}
