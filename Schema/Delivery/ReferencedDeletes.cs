// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// A preview's look at the deletes of a run: a row that the files no longer have is not deleted while another row references it,
/// and the deploy fails. It compares the tables as they are now with what the run's files would leave, and changes nothing.
/// </summary>
internal static class ReferencedDeletes
{
    private sealed record Key(string Name, string Schema, string Table, List<(string Column, string Referenced)> Columns, bool IntoItsOwnTable);

    /// <summary>A delivery of the run, with the content it delivers.</summary>
    private sealed record Delivered(DataDelivery Delivery, DataDeliveryProcessor.DeliveryContent Content);

    internal static void Warn(DataDeliveryContext context, Dictionary<IDeliverableTable, List<(int Index, DataDelivery Delivery)>> appliedByTable,
        Func<IDeliverableTable, int, DataDelivery, DataDeliveryProcessor.DeliveryContent> contentOf)
    {
        if (context.Command == null) return;
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        var dropped = (context.WouldBeDropped?.Invoke() ?? []).Select(Plain).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (table, applied) in appliedByTable)
        {
            if (!applied.Any(a => DataDeliveryProcessor.Deletes(a.Delivery))) continue;
            var schema = SchemaOf(context, table);
            List<Key> keys;
            try { keys = KeysInto(platform, context.Command, Identifier.Unwrap(schema.Trim(), platform), Identifier.Unwrap(table.Name.Trim(), platform)); }
            catch (DbException ex) { NotChecked(context, table, ex); continue; }
            foreach (var (index, delivery) in applied.Where(a => DataDeliveryProcessor.Deletes(a.Delivery)))
            {
                var deleting = new Delivered(delivery, contentOf(table, index, delivery));
                foreach (var key in keys.Where(k => !dropped.Contains(Plain($"{k.Schema}.{k.Table}")) && !dropped.Contains(Plain($"{k.Schema}.{k.Table}.{k.Name}"))
                                                    && !(platform == Platform.MySQL && (dropped.Contains(Plain(k.Table)) || dropped.Contains(Plain($"{k.Table}.{k.Name}"))))))
                    try { WarnOf(context, platform, table, deleting, key, appliedByTable, contentOf); }
                    catch (SystemException ex) when (ex is DbException or InvalidOperationException or DataException or NotSupportedException) { NotChecked(context, table, ex); }
            }
        }
    }

    // The steps spell a name with and without its quotes.
    private static string Plain(string name) => string.Concat(name.Where(c => c is not ('[' or ']' or '"' or '`')));

    private static string SchemaOf(DataDeliveryContext context, IDeliverableTable table) => DataDeliveryProcessor.GetSchemaOrDb(table, context.DatabaseName, context.Platform, context.SchemaName);

    private static void NotChecked(DataDeliveryContext context, IDeliverableTable table, Exception why) =>
        context.ProgressLog?.Invoke($"    {DataDeliveryHelper.GetTableKey(table, context.Platform)}: not checked whether another row still references one that would be deleted ({why.Message}). The deploy checks it.");

    private static void WarnOf(DataDeliveryContext context, Platform platform, IDeliverableTable table, Delivered deleting, Key key,
        Dictionary<IDeliverableTable, List<(int Index, DataDelivery Delivery)>> appliedByTable, Func<IDeliverableTable, int, DataDelivery, DataDeliveryProcessor.DeliveryContent> contentOf)
    {
        var child = appliedByTable.Keys.Where(t => Names(t, StringComparison.Ordinal)).Concat(platform == Platform.PostgreSQL ? [] : appliedByTable.Keys.Where(t => Names(t, StringComparison.OrdinalIgnoreCase))).FirstOrDefault();
        bool Names(IDeliverableTable t, StringComparison comparison) => string.Equals(Identifier.Unwrap(t.Name.Trim(), platform), key.Table, comparison)
            && string.Equals(Identifier.Unwrap(SchemaOf(context, t).Trim(), platform), key.Schema, platform == Platform.PostgreSQL ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        var deliveries = child == null ? [] : appliedByTable[child].Select(a => new Delivered(a.Delivery, contentOf(child, a.Index, a.Delivery))).ToList();
        if (deliveries.Count > 1) throw new InvalidOperationException($"{key.Table} has {deliveries.Count} deliveries in this run");

        var sql = new Sql(platform);
        var gone = Gone(context, platform, sql, table, deleting, key);
        var found = new Dictionary<string, object[]>(StringComparer.Ordinal);
        foreach (var (before, references) in References(context, platform, sql, child, deliveries.FirstOrDefault(), key))
        {
            using var zone = DataDeliveryProcessor.PinsTimeZone(context, deleting.Delivery) ? MySqlSessionSettings.UseTimeZone(context.Command, deleting.Delivery.TimeZone) : null;
            context.Command.Parameters.Clear();
            context.Command.CommandText = $"{gone.Before}{before}SELECT DISTINCT {Columns("V", "k")}\n  FROM (\n{gone.Query}\n) {sql.As("V")}\n  JOIN (\n{references}\n) {sql.As("R")}\n" +
                                          $"    ON {string.Join(" AND ", key.Columns.Select((_, i) => $"R.{sql.Name($"f{i}")} = V.{sql.Name($"k{i}")}"))}";
            using var reader = context.Command.ExecuteReader();
            while (reader.Read())
            {
                var values = key.Columns.Select((_, i) => reader.GetValue(i)).ToArray();
                found.TryAdd(string.Join("\0", values.Select(Text)), values);
            }
        }
        if (found.Count == 0) return;

        string Columns(string alias, string prefix) => string.Join(", ", key.Columns.Select((_, i) => $"{alias}.{sql.Name($"{prefix}{i}")}"));
        var example = string.Join(" and ", key.Columns.Select((c, i) => $"{c.Referenced} is {Text(found.Values.First()[i])}"));
        var tableKey = DataDeliveryHelper.GetTableKey(table, context.Platform);
        var warning = MergeScriptHelper.TheDeployWouldFail($"{(found.Count == 1 ? "1 row" : $"{found.Count.ToString(CultureInfo.InvariantCulture)} rows")} that '{deleting.Delivery.ContentFile}' does not have would be deleted, and {key.Table} " +
            $"still references {(found.Count == 1 ? "it" : "them")} by {key.Name}: {(found.Count == 1 ? "the row" : "for example the row")} whose {example}. Keep {(found.Count == 1 ? "the row" : "the rows")} in the file, or take the reference off.");
        (context.WarningLog ?? context.ProgressLog)?.Invoke($"    {tableKey}: {warning}");
        context.RecordWouldFail?.Invoke(tableKey, warning[MergeScriptHelper.WouldFailWarning.Length..]);
    }

    private static string Text(object value) => value is DBNull ? "NULL" : value is byte[] bytes ? Convert.ToHexString(bytes) : Convert.ToString(value, CultureInfo.InvariantCulture);

    // The values of the rows the delivery would delete that the foreign key references.
    private static (string Before, string Query) Gone(DataDeliveryContext context, Platform platform, Sql sql, IDeliverableTable table, Delivered deleting, Key key)
    {
        var rows = Rows(context, platform, table, deleting, [], 0);
        return (rows.Before, $"SELECT {rows.Hint}DISTINCT {string.Join(", ", key.Columns.Select((c, i) => $"{sql.Table}.{sql.Name(c.Referenced)} AS {sql.Name($"k{i}")}"))}\n" +
                             $"  FROM {Target(context, sql, table, SchemaOf(context, table), table.Name, deleting.Delivery)}\n  LEFT JOIN {rows.Rows}\n    ON {rows.Match}\n" +
                             $" WHERE {sql.IsDelivered} IS NULL AND {sql.Table}.{sql.Name(Goes)} = 1");
    }

    private const string Goes = "_ss_goes";

    // The table, and for each row whether the delivery's filter lets it be deleted. The filter sees the table alone, as it does in the delivery.
    private static string Target(DataDeliveryContext context, Sql sql, IDeliverableTable table, string schema, string name, DataDelivery delivery)
    {
        var filter = delivery == null ? null : DataDeliveryProcessor.ResolveMergeFilter(delivery.MergeFilter, context.SchemaName);
        var only = sql.Platform == Platform.PostgreSQL && table != null && delivery?.MergeUpdateDescendents != true ? "ONLY " : "";
        return $"(SELECT {sql.Table}.*, {(string.IsNullOrWhiteSpace(filter) ? "1" : $"CASE WHEN ({filter}) THEN 1 ELSE 0 END")} AS {sql.Name(Goes)} FROM {only}{sql.Name(Identifier.Unwrap(schema.Trim(), sql.Platform))}.{sql.Name(Identifier.Unwrap(name.Trim(), sql.Platform))} {sql.As(sql.Table)}) {sql.As(sql.Table)}";
    }

    // The references there are after the run: those of the stored rows that it leaves as they are, those of the rows it updates, and those of the rows it adds.
    private static IEnumerable<(string Before, string Query)> References(DataDeliveryContext context, Platform platform, Sql sql, IDeliverableTable child, Delivered delivered, Key key)
    {
        string Select(Func<string, string> value, string hint = "") => $"SELECT {hint}{string.Join(", ", key.Columns.Select((c, i) => $"{value(c.Column)} AS {sql.Name($"f{i}")}"))}\n  FROM ";
        string Stored(string column) => $"{sql.Table}.{sql.Name(column)}";
        if (delivered == null)
        {
            yield return ("", $"{Select(Stored)}{Target(context, sql, null, key.Schema, key.Table, null)}");
            yield break;
        }
        var rows = Rows(context, platform, child, delivered, [.. key.Columns.Select(c => c.Column)], 1);
        var table = Target(context, sql, child, key.Schema, key.Table, delivered.Delivery);
        var updates = DataDeliveryProcessor.Updates(delivered.Delivery) && key.Columns.Exists(c => rows.Columns.Contains(c.Column));
        var deletes = DataDeliveryProcessor.Deletes(delivered.Delivery);
        var isThere = $"{sql.IsDelivered} = 1";
        var stays = deletes ? $"({(updates ? "" : $"{isThere} OR ")}{sql.Table}.{sql.Name(Goes)} = 0)" : "1 = 1";
        if (!deletes && !updates) yield return ("", Select(Stored) + table);
        else yield return (rows.Before, $"{Select(Stored, rows.Hint)}{table}\n  LEFT JOIN {rows.Rows}\n    ON {rows.Match}\n WHERE {(updates ? $"{sql.IsDelivered} IS NULL AND " : "")}{stays}");
        // InnoDB refuses to delete a row that references itself, and a reference that has to have a value cannot be taken off first.
        if (deletes && platform == Platform.MySQL && key.IntoItsOwnTable && key.Columns.TrueForAll(c => child.DeliverableColumns.Any(d => !d.Nullable && string.Equals(Identifier.Unwrap(d.Name.Trim(), platform), c.Column, StringComparison.OrdinalIgnoreCase))))
            yield return (rows.Before, $"{Select(Stored, rows.Hint)}{table}\n  LEFT JOIN {rows.Rows}\n    ON {rows.Match}\n WHERE {sql.IsDelivered} IS NULL AND {string.Join(" AND ", key.Columns.Select(c => $"{Stored(c.Column)} = {Stored(c.Referenced)}"))}");
        if (updates)
            yield return (rows.Before, $"{Select(c => rows.Columns.Contains(c) ? rows.Value(c) : Stored(c), rows.Hint)}{table}\n  JOIN {rows.Rows}\n    ON {rows.Match}");
        if (key.Columns.TrueForAll(c => rows.Columns.Contains(c.Column)))
            yield return (rows.Before, $"{Select(rows.Value)}{rows.New}");
    }

    private static MergeScriptHelper.DeliveredRows Rows(DataDeliveryContext context, Platform platform, IDeliverableTable table, Delivered delivered, IReadOnlyCollection<string> columns, int number)
    {
        var schema = SchemaOf(context, table);
        var keys = string.IsNullOrWhiteSpace(delivered.Delivery.MatchColumns) ? context.ScriptHelper.GetKeyColumns(context.Command, schema, table.Name) : delivered.Delivery.MatchColumns;
        return MergeScriptHelper.RowsToCompare(platform, context.Command, schema, table.Name, delivered.Content.Data, keys, columns, delivered.Content.Encoding,
            delivered.Content.Columns ?? delivered.Delivery.Columns, delivered.Delivery.MergeUpdateDescendents, context.MySqlServerVersionNum, number);
    }

    private sealed class Sql(Platform platform)
    {
        internal Platform Platform => platform;
        internal string Table => platform == Platform.PostgreSQL ? "\"Target\"" : "Target";
        internal string IsDelivered => $"{(platform == Platform.MySQL ? "jt" : platform == Platform.PostgreSQL ? "\"Source\"" : "Source")}.{Name(MergeScriptHelper.DeliveredRows.IsDelivered)}";
        internal string Name(string name) => RowNeeds.Quoted(platform, name);
        internal string As(string alias) => $"AS {alias}";
    }

    // The foreign keys into the table that stop a delete. One that sets the reference to NULL does not, and one that cascades was refused before.
    private static List<Key> KeysInto(Platform platform, IDbCommand command, string schema, string table)
    {
        MergeScriptHelper.BindIdentifierParameters(command, ("@schema", schema), ("@table", table));
        command.CommandText = platform switch
        {
            Platform.SqlServer => """
SELECT fk.[name], SCHEMA_NAME(ch.[schema_id]), ch.[name], COL_NAME(c.parent_object_id, c.parent_column_id), COL_NAME(c.referenced_object_id, c.referenced_column_id)
  FROM sys.foreign_keys fk
  JOIN sys.objects ch ON ch.[object_id] = fk.parent_object_id
  JOIN sys.foreign_key_columns c ON c.constraint_object_id = fk.[object_id]
 WHERE fk.referenced_object_id = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@table)) AND fk.is_disabled = 0 AND fk.delete_referential_action = 0
 ORDER BY fk.[object_id], c.constraint_column_id
""",
            // A partition's own copy of the key is the table's. Before 18 every key is enforced.
            Platform.PostgreSQL => """
SELECT c.conname, n.nspname, ch.relname, a.attname, r.attname
  FROM pg_catalog.pg_constraint c
  JOIN pg_catalog.pg_class ch ON ch.oid = c.conrelid
  JOIN pg_catalog.pg_namespace n ON n.oid = ch.relnamespace
 CROSS JOIN LATERAL unnest(c.conkey, c.confkey) WITH ORDINALITY AS k(own, referenced, place)
  JOIN pg_catalog.pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = k.own
  JOIN pg_catalog.pg_attribute r ON r.attrelid = c.confrelid AND r.attnum = k.referenced
 WHERE c.contype = 'f' AND c.confdeltype IN ('a', 'r') AND c.conparentid = 0 AND to_jsonb(c) ->> 'conenforced' IS DISTINCT FROM 'false'
   AND c.confrelid = to_regclass(quote_ident(@schema) || '.' || quote_ident(@table))
 ORDER BY c.oid, k.place
""",
            _ => $"""
SELECT rc.CONSTRAINT_NAME, rc.CONSTRAINT_SCHEMA, rc.TABLE_NAME
  FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS rc
 WHERE {MySqlNameMatch.Folded("rc.UNIQUE_CONSTRAINT_SCHEMA", "@schema")} AND {MySqlNameMatch.Folded("rc.REFERENCED_TABLE_NAME", "@table")}
   AND rc.DELETE_RULE IN ('RESTRICT', 'NO ACTION')
"""
        };
        bool IsOwn(string childSchema, string child) => string.Equals(childSchema, schema, StringComparison.OrdinalIgnoreCase) && string.Equals(child, table, StringComparison.OrdinalIgnoreCase);
        var keys = new List<Key>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                if (platform == Platform.MySQL) { keys.Add(new Key(reader.GetString(0), reader.GetString(1), reader.GetString(2), [], IsOwn(reader.GetString(1), reader.GetString(2)))); continue; }
                var (name, childSchema, child) = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
                if (keys.Count == 0 || keys[^1].Name != name || keys[^1].Schema != childSchema || keys[^1].Table != child) keys.Add(new Key(name, childSchema, child, [], IsOwn(childSchema, child)));
                keys[^1].Columns.Add((reader.GetString(3), reader.GetString(4)));
            }
        if (platform == Platform.MySQL)
            foreach (var key in keys)
            {
                MergeScriptHelper.BindIdentifierParameters(command, ("@schema", key.Schema), ("@table", key.Table), ("@name", key.Name));
                command.CommandText = $"""
SELECT k.COLUMN_NAME, k.REFERENCED_COLUMN_NAME
  FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE k
 WHERE {MySqlNameMatch.Folded("k.TABLE_SCHEMA", "@schema")} AND {MySqlNameMatch.Folded("k.TABLE_NAME", "@table")} AND {MySqlNameMatch.Folded("k.CONSTRAINT_NAME", "@name")}
   AND k.REFERENCED_TABLE_NAME IS NOT NULL
 ORDER BY k.ORDINAL_POSITION
""";
                using var reader = command.ExecuteReader();
                while (reader.Read()) key.Columns.Add((reader.GetString(0), reader.GetString(1)));
            }
        command.Parameters.Clear();
        return keys;
    }
}
