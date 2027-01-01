// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// Deferred merge script assembly. Builds platform-specific merge scripts
/// that NULL specified FK columns for 2-pass data delivery. Uses IMergeScriptHelper
/// fragments for standard column info and GetColumnMetadata for type details needed
/// to generate proper NULL casts.
/// </summary>
internal static class DeferredMergeBuilder
{
    /// <summary>What a script does. The last three are for a file in which two rows share their key, so that a row is not found by its key alone.</summary>
    internal enum Step
    {
        /// <summary>Adds the rows whose key the table does not have, their references NULL, and notes the keys where a table is named for them.</summary>
        Add,
        /// <summary>Fills the references of the rows with a noted key.</summary>
        Fill,
        /// <summary>Only notes the keys the table does not have.</summary>
        NoteKeys,
        /// <summary>Adds the rows whose key was noted.</summary>
        AddNoted,
        /// <summary>Fills the references of the rows with a noted key, each found by its other values too, and refuses a row it did not find.</summary>
        FillByAllValues
    }

    public static string Build(IMergeScriptHelper helper, IDbCommand cmd, string platform,
        string schemaOrDb, string tableName, string tableData, string keyColumns,
        bool disableTriggers, List<string> deferredColumns,
        bool disableRules = false, bool updateDescendents = false, int pgServerVersionNum = 0,
        string contentEncoding = "Json", string addedRows = null, Step step = Step.Add, string declaredColumns = null)
    {
        var isXml = string.Equals(contentEncoding, "Xml", StringComparison.OrdinalIgnoreCase);
        // As MergeScriptHelper.BuildMergeScript does: an object or array value arrives compact (#567).
        if (!isXml) tableData = JsonText.Minify(tableData);

        if (platform.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
            return BuildSqlServer(helper, cmd, schemaOrDb, tableName, tableData, keyColumns, disableTriggers, deferredColumns, isXml, addedRows, step, declaredColumns);
        if (platform.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase))
            return BuildPostgreSql(helper, cmd, schemaOrDb, tableName, tableData, keyColumns, disableTriggers, deferredColumns, disableRules, updateDescendents, pgServerVersionNum, isXml, addedRows, step, declaredColumns);
        if (platform.Equals("MySQL", StringComparison.OrdinalIgnoreCase))
        {
            // B3: MySQL/MariaDB reject dynamic XPath outright, so an Xml-encoded deferred pass is
            // converted to JSON once, up front, and shredded through the same unchanged JSON row source
            // BuildMySql already uses for a hand-authored JSON payload.
            var mySqlTableData = isXml ? MergeScriptHelper.XmlPayloadToJson(tableData, MergeScriptHelper.JsonColumnNames(Platform.MySQL, cmd, schemaOrDb, tableName)) : tableData;
            return BuildMySql(cmd, schemaOrDb, tableName, mySqlTableData, deferredColumns, keyColumns, addedRows, step, declaredColumns, isXml);
        }

        throw new ArgumentException($"Unsupported platform: {platform}", nameof(platform));
    }

    // An insert-only delivery must not touch a row that was there before it, so its first pass notes the keys it is about to
    // add in a temporary table, and the second fills the deferred columns of those rows only. When a fill is refused, the
    // same keys say which rows to take back: left in the table, the next insert-only delivery would skip them unfilled.

    /// <summary>The statements that take back the rows a first pass added, in one transaction: every reference first, so
    /// that rows that reference each other can go.</summary>
    public static string BuildTakeBack(IMergeScriptHelper helper, IDbCommand cmd, string platform,
        IReadOnlyList<(string SchemaOrDb, string Table, string KeyColumns, List<string> Deferred, bool Descendants, string AddedRows, bool DisableTriggers, bool DisableRules)> units)
    {
        var clears = new List<string>();
        var deletes = new List<string>();
        // The rows went in with the delivery's triggers and rules off, so they go out the same way.
        var (declares, off, on) = (new List<string>(), new List<string>(), new List<string>());
        foreach (var unit in units)
        {
            var isMySql = platform.Equals("MySQL", StringComparison.OrdinalIgnoreCase);
            var isSqlServer = platform.Equals("SqlServer", StringComparison.OrdinalIgnoreCase);
            var engine = isMySql ? Platform.MySQL : isSqlServer ? Platform.SqlServer : Platform.PostgreSQL;
            var schema = Identifier.Unwrap(unit.SchemaOrDb.Trim(), engine);
            var table = Identifier.Unwrap(unit.Table.Trim(), engine);
            var deferred = unit.Deferred.Select(c => Identifier.Unwrap(c.Trim(), engine)).ToList();
            if (isMySql)
            {
                var columns = MergeScriptHelper.GetColumnInfoMySql(cmd, schema, table, excludeAutoIncrement: false);
                var merge = new MergeScriptHelper.RowMergeMySql(schema, table, columns, "",
                    MergeScriptHelper.KeysInDataMySql(cmd, schema, table, unit.KeyColumns, columns), portableCollation: false, hasTextTwins: false, isMariaDb: false);
                clears.Add(merge.ClearAdded(deferred, unit.AddedRows));
                deletes.Insert(0, merge.DeleteAdded(unit.AddedRows));
                continue;
            }
            var stored = helper.GetColumnMetadata(cmd, schema, table) ?? [];
            var match = helper.GetMatchColumns(MergeScriptHelper.MarkNullableKeys(engine, unit.KeyColumns, stored), stored);
            if (isSqlServer)
            {
                var target = $"{SqlQuote(schema)}.{SqlQuote(table)}";
                var memoryOptimized = (MergeScriptHelper.SqlServerTargetFlags(cmd, schema, table) & 2) != 0;
                var hint = memoryOptimized ? " WITH (SNAPSHOT)" : "";
                // A memory-optimized table's triggers cannot be changed inside a transaction.
                if (unit.DisableTriggers && !memoryOptimized)
                {
                    var suffix = $"_{off.Count}";
                    off.Add(MergeScriptHelper.TriggersOffSqlServer(target, inTransaction: false, suffix));
                    on.Add($"EXEC (@v_ss_TriggersOn{suffix});");
                }
                var added = $" WHERE EXISTS (SELECT 1 FROM {SqlAdded(unit.AddedRows)} AS Source WHERE {match});";
                clears.Add($"UPDATE Target SET {string.Join(", ", deferred.Select(c => $"{SqlQuote(c)} = NULL"))} FROM {target} AS Target{hint}{added}");
                deletes.Insert(0, $"DELETE Target FROM {target} AS Target{hint}{added}");
            }
            else
            {
                var name = $"{MergeScriptHelper.PgQuote(schema)}.{MergeScriptHelper.PgQuote(table)}";
                var backOn = $"back_on_{off.Count}";
                if (MergeScriptHelper.SwitchesOffPostgreSql(name, unit.Descendants, unit.DisableTriggers, unit.DisableRules, backOn) is { Length: > 0 } switchesOff)
                {
                    declares.Add($"  {backOn} TEXT;");
                    off.Add(switchesOff);
                    on.Add(MergeScriptHelper.SwitchesOnPostgreSql(backOn));
                }
                var target = $"{(unit.Descendants ? "" : "ONLY ")}{name} AS \"Target\"";
                var added = $" WHERE EXISTS (SELECT 1 FROM {PgAdded(unit.AddedRows)} AS \"Source\" WHERE {match});";
                clears.Add($"UPDATE {target} SET {string.Join(", ", deferred.Select(c => $"{MergeScriptHelper.PgQuote(c)} = NULL"))}{added}");
                deletes.Insert(0, $"DELETE FROM {target}{added}");
            }
        }
        var statements = string.Join("\n", off.Concat(clears).Concat(deletes).Concat(on));
        // Without XACT_ABORT a refused statement would leave the rest of the batch to run and commit.
        if (platform.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
            return $"SET XACT_ABORT ON;\nBEGIN TRANSACTION;\n{statements}\nCOMMIT TRANSACTION;\nSET XACT_ABORT OFF;";
        if (!platform.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase)) return statements;
        // A block, not BEGIN and COMMIT: a refused statement would leave the session in a failed transaction.
        var tag = MergeScriptHelper.PostgreSqlDataBlockTag(statements);
        return $"DO {tag}\n{(declares.Count > 0 ? $"DECLARE\n{string.Join("\n", declares)}\n" : "")}BEGIN\n{statements}\nEND {tag};";
    }

    /// <summary>Creates the table the first pass notes its keys in, typed as the target's. Run on the session itself: one
    /// created inside the delivery's own script would be dropped with that script's scope. The union drops IDENTITY.</summary>
    public static string BuildAddedRowsTableSqlServer(string schemaOrDb, string tableName, string keyColumns, string addedRows)
    {
        var target = $"{SqlQuote(Identifier.Unwrap(schemaOrDb.Trim(), Platform.SqlServer))}.{SqlQuote(Identifier.Unwrap(tableName.Trim(), Platform.SqlServer))}";
        var keys = string.Join(", ", KeyNames(keyColumns, Platform.SqlServer).Select(SqlQuote));
        return $"IF OBJECT_ID(N'tempdb..{SqlAdded(addedRows)}') IS NOT NULL DROP TABLE {SqlAdded(addedRows)};\n" +
               $"SELECT TOP (0) {keys} INTO {SqlAdded(addedRows)} FROM (SELECT {keys} FROM {target} UNION ALL SELECT {keys} FROM {target}) AS K;";
    }

    private const string NotedKeys = "_ss_new_keys";

    private static List<string> KeyNames(string keyColumns, Platform platform) =>
        Identifier.SplitDelimitedList(keyColumns, platform).Select(c => Identifier.Unwrap(c.Trim().TrimStart('*').Trim(), platform)).ToList();

    private static string SqlAdded(string name) => $"[#{name}]";
    private static string PgAdded(string name) => $"pg_temp.{MergeScriptHelper.PgQuote(name)}";

    #region SQL Server

    private static string SqlQuote(string name) => $"[{Identifier.EscapeDelimited(name, Platform.SqlServer)}]";

    private static string BuildSqlServer(IMergeScriptHelper helper, IDbCommand cmd,
        string schemaOrDb, string tableName, string tableData, string keyColumns,
        bool disableTriggers, List<string> deferredColumns, bool isXml = false, string addedRows = null, Step step = Step.Add, string declaredColumns = null)
    {
        var schema = Identifier.Unwrap(schemaOrDb.Trim(), Platform.SqlServer);
        var table = Identifier.Unwrap(tableName.Trim(), Platform.SqlServer);
        var target = $"[{Identifier.EscapeDelimited(schema, Platform.SqlServer)}].[{Identifier.EscapeDelimited(table, Platform.SqlServer)}]";
        var deferredSet = new HashSet<string>(deferredColumns.Select(c => Identifier.Unwrap(c.Trim(), Platform.SqlServer)), StringComparer.InvariantCultureIgnoreCase);

        var fill = step is Step.Fill or Step.FillByAllValues;
        var asNull = fill ? new HashSet<string>() : deferredSet;

        // The columns the content carries, as one pass delivers them: any other keeps its value, or takes its default in a new row.
        var columns = helper.GetColumnMetadata(cmd, schemaOrDb, tableName) ?? [];
        (tableData, var dataKeys) = MergeScriptHelper.AlignContent(tableData, isXml, false, declaredColumns, false, Platform.SqlServer, tableName, columns.Select(c => c.Name).ToList());
        keyColumns = MergeScriptHelper.MarkNullableKeys(Platform.SqlServer, keyColumns, columns);
        MergeScriptHelper.AddNullKeys(Platform.SqlServer, dataKeys, keyColumns, columns);
        var matchColumns = helper.GetMatchColumns(keyColumns, columns);
        if (dataKeys != null) columns = columns.Where(c => dataKeys.Contains(c.Name)).ToList();
        deferredSet.RemoveWhere(d => !columns.Exists(c => deferredSet.Comparer.Equals(c.Name, d)));
        if (fill && deferredSet.Count == 0) return "";
        var insertColumns = helper.GetInsertColumns(cmd, schemaOrDb, tableName, dataKeys);
        var identityInsert = !fill && columns.Exists(c => c.IsIdentity) && helper.NeedsIdentityInsert(cmd, schemaOrDb, tableName);

        MergeScriptHelper.RefuseSridClash(Platform.SqlServer, columns, isXml ? MergeScriptHelper.GetXmlDataKeys(tableData) : MergeScriptHelper.GetJsonDataKeys(tableData));
        if (!isXml) MergeScriptHelper.RefuseStructuresSqlServer(tableData, columns);
        MergeScriptHelper.RefuseOffsets(Platform.SqlServer, tableData, isXml, columns);
        // An insert-only pass, written as INSERT ... WHERE NOT EXISTS rather than MERGE: SQL Server refuses MERGE on a
        // memory-optimized table and on an append-only ledger table, which the first pass delivers without one. A
        // memory-optimized table needs the SNAPSHOT hint to be read inside an explicit transaction.
        var memoryOptimized = (MergeScriptHelper.SqlServerTargetFlags(cmd, schema, table) & 2) != 0;
        var hint = memoryOptimized ? " WITH (SNAPSHOT)" : "";

        var source = new StringBuilder();
        source.AppendLine("  FROM (");
        if (isXml)
        {
            source.AppendLine(CultureInfo.InvariantCulture, $"  SELECT {BuildDeferredXmlSelectColumnsSqlServer(columns, asNull)}");
            source.AppendLine("    FROM @v_xml.nodes('/rows/row') AS Src(n)");
        }
        else
        {
            source.AppendLine(CultureInfo.InvariantCulture, $"  SELECT {BuildDeferredSelectColumnsSqlServer(columns, asNull)}");
            source.AppendLine("    FROM OPENJSON(@v_json)");
            source.AppendLine("    WITH (");
            source.AppendLine(CultureInfo.InvariantCulture, $"{helper.GetJsonColumnDefinitions(cmd, schemaOrDb, tableName, dataKeys)}");
            source.AppendLine("    )");
        }
        source.AppendLine(") AS Source");
        var isNew = $" WHERE NOT EXISTS (SELECT 1 FROM {target} AS Target{hint} WHERE {matchColumns});";
        var isNoted = $" WHERE EXISTS (SELECT 1 FROM {SqlAdded(addedRows)} AS Target WHERE {matchColumns})";
        static string Same(IEnumerable<MergeColumnInfo> compared) =>
            MergeScriptHelper.BuildUpdateCompareSqlServer(compared) is { Length: > 0 } differ ? $"CASE WHEN {differ} THEN 1 ELSE 0 END = 0" : "1 = 1";
        var values = columns.Where(c => !KeyNames(keyColumns, Platform.SqlServer).Contains(c.Name, StringComparer.OrdinalIgnoreCase)).ToList();

        var sb = new StringBuilder();
        // XML data type methods (.nodes()/.value()) require QUOTED_IDENTIFIER ON; emit it so the script is
        // self-sufficient regardless of the executing session's setting (verified on SQL Server 2008 R2).
        if (isXml) sb.AppendLine("SET QUOTED_IDENTIFIER ON;").AppendLine();
        sb.AppendLine(isXml
            ? $"DECLARE @v_xml XML = {MergeScriptHelper.XmlLiteralSqlServer($"N'{MergeScriptHelper.SqlServerDataLiteralBody(tableData, true)}'")};"
            : $"DECLARE @v_json NVARCHAR(MAX) = N'{MergeScriptHelper.SqlServerDataLiteralBody(tableData, false)}';");
        sb.AppendLine();
        if (!fill) sb.Append(MergeScriptHelper.RefuseUnfitTextSqlServer(columns, isXml, keyColumns, target, hint, updatesRows: false));
        if (addedRows != null && step is Step.Add or Step.NoteKeys)
        {
            var keys = KeyNames(keyColumns, Platform.SqlServer).Select(SqlQuote).ToList();
            sb.AppendLine(CultureInfo.InvariantCulture, $"INSERT INTO {SqlAdded(addedRows)} ({string.Join(", ", keys)}) SELECT {string.Join(", ", keys.Select(k => $"Source.{k}"))}");
            sb.Append(source).AppendLine(isNew);
        }
        if (step == Step.NoteKeys) return sb.ToString();
        if (disableTriggers) sb.Append(MergeScriptHelper.TriggersOffSqlServer(target, inTransaction: !memoryOptimized));
        if (disableTriggers && memoryOptimized) sb.AppendLine("BEGIN TRY");
        if (identityInsert) sb.AppendLine(CultureInfo.InvariantCulture, $"SET IDENTITY_INSERT {target} ON;");
        if (fill)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"UPDATE Target SET {string.Join(", ", deferredSet.Select(c => $"{SqlQuote(c)} = Source.{SqlQuote(c)}"))}");
            sb.Append(source).AppendLine(CultureInfo.InvariantCulture, $"  JOIN {target} AS Target{hint} ON {matchColumns}");
            sb.AppendLine(CultureInfo.InvariantCulture, $" WHERE ({string.Join(" OR ", deferredSet.Select(c => $"Source.{SqlQuote(c)} IS NOT NULL"))})");
            if (step == Step.FillByAllValues) sb.AppendLine(CultureInfo.InvariantCulture, $"   AND {Same(values.Where(c => !deferredSet.Contains(c.Name)))}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"   AND EXISTS (SELECT 1 FROM {SqlAdded(addedRows)} AS Source WHERE {matchColumns});");
            if (step == Step.FillByAllValues)
                sb.Append("IF EXISTS (SELECT 1\n").Append(source).AppendLine(CultureInfo.InvariantCulture, $"{isNoted}\n   AND NOT EXISTS (SELECT 1 FROM {target} AS Target{hint} WHERE {matchColumns} AND {Same(values)}))")
                    .AppendLine(CultureInfo.InvariantCulture, $"  RAISERROR(N'Two rows of the data would change the same row of {target.Replace("'", "''").Replace("%", "%%")}.', 16, 1);");
        }
        else
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"INSERT INTO {target} (");
            sb.AppendLine(CultureInfo.InvariantCulture, $" {insertColumns}");
            sb.AppendLine(")");
            sb.AppendLine("SELECT");
            sb.AppendLine(string.Join(",\r\n", Identifier.SplitDelimitedList(insertColumns, Platform.SqlServer).Select(c => $"        Source.{c}")));
            sb.Append(source).AppendLine(step == Step.AddNoted ? $"{isNoted};" : isNew);
        }
        if (identityInsert) sb.AppendLine(CultureInfo.InvariantCulture, $"SET IDENTITY_INSERT {target} OFF;");
        if (disableTriggers && memoryOptimized) sb.AppendLine("END TRY\r\nBEGIN CATCH\r\nEXEC (@v_ss_TriggersOn);\r\nTHROW;\r\nEND CATCH;\r\nEXEC (@v_ss_TriggersOn);");
        else if (disableTriggers) sb.Append(MergeScriptHelper.TriggersOnInTransactionSqlServer);

        return sb.ToString();
    }

    private static string BuildDeferredSelectColumnsSqlServer(List<MergeColumnInfo> columns, HashSet<string> deferredSet)
    {
        if (columns == null || columns.Count == 0) return "*";

        return string.Join(",", columns.Select(c =>
        {
            if (deferredSet.Contains(c.Name))
                return $"CAST(NULL AS {c.JsonParseType}) AS {SqlQuote(c.Name)}";
            if (c.IsGeometry)
                return $"{c.DataType.ToLowerInvariant()}::STGeomFromText({SqlQuote(c.Name)}, COALESCE({SqlQuote(c.Name + ".STSrid")}, {MergeScriptHelper.DefaultSridSqlServer(c.DataType)})) AS {SqlQuote(c.Name)}";
            if (MergeScriptHelper.ReadTwiceFromJsonSqlServer(c))
                return $"{MergeScriptHelper.EitherReadingSqlServer(columns, c)} AS {SqlQuote(c.Name)}";
            return $"{SqlQuote(c.Name)}";
        }));
    }

    // B1: XML-shred twin of BuildDeferredSelectColumnsSqlServer — shreds the <c n="Col">value</c> delivery
    // shape with .value() instead of reading OPENJSON WITH columns, keeping the deferred-FK NULLing and the
    // per-type handling (geometry WKT+SRID, binary base64, xml as NVARCHAR(MAX)) identical.
    private static string BuildDeferredXmlSelectColumnsSqlServer(List<MergeColumnInfo> columns, HashSet<string> deferredSet)
    {
        if (columns == null || columns.Count == 0) return "*";

        static string Node(string name, bool canBeEmpty = false) => $"({MergeScriptHelper.XPathNode(name, canBeEmpty)})[1]";

        return string.Join(",", columns.Select(c =>
        {
            if (deferredSet.Contains(c.Name))
                return $"CAST(NULL AS {c.JsonParseType}) AS {SqlQuote(c.Name)}";
            if (c.IsGeometry)
                return $"{c.DataType.ToLowerInvariant()}::STGeomFromText(Src.n.value(N'{Node(c.Name)}','NVARCHAR(MAX)'), COALESCE(Src.n.value(N'{Node(c.Name + ".STSrid")}','INT'), {MergeScriptHelper.DefaultSridSqlServer(c.DataType)})) AS {SqlQuote(c.Name)}";
            if (c.IsBinary)
                return $"Src.n.value(N'xs:base64Binary({Node(c.Name, true)})','{c.JsonParseType}') AS {SqlQuote(c.Name)}";
            if (c.IsXml)
                return $"Src.n.value(N'{Node(c.Name)}','NVARCHAR(MAX)') AS {SqlQuote(c.Name)}";
            return $"{MergeScriptHelper.InColumnCollationSqlServer($"Src.n.value(N'{Node(c.Name, MergeScriptHelper.IsSqlServerCharacterType(c.DataType))}','{c.JsonParseType}')", c)} AS {SqlQuote(c.Name)}";
        }));
    }

    #endregion

    #region PostgreSQL

    private static string BuildPostgreSql(IMergeScriptHelper helper, IDbCommand cmd,
        string schemaOrDb, string tableName, string tableData, string keyColumns,
        bool disableTriggers, List<string> deferredColumns,
        bool disableRules, bool updateDescendents, int pgServerVersionNum = 0, bool isXml = false,
        string addedRows = null, Step step = Step.Add, string declaredColumns = null)
    {
        var schema = Identifier.Unwrap(schemaOrDb.Trim(), Platform.PostgreSQL);
        var table = Identifier.Unwrap(tableName.Trim(), Platform.PostgreSQL);
        var target = $"{MergeScriptHelper.PgQuote(schema)}.{MergeScriptHelper.PgQuote(table)}";
        var deferredSet = new HashSet<string>(deferredColumns.Select(c => Identifier.Unwrap(c.Trim(), Platform.PostgreSQL)), StringComparer.InvariantCultureIgnoreCase);

        var fill = step is Step.Fill or Step.FillByAllValues;
        var identAndSeq = fill ? null : helper.GetIdentitySequence(cmd, schemaOrDb, tableName);
        var asNull = fill ? new HashSet<string>() : deferredSet;

        var columns = helper.GetColumnMetadata(cmd, schemaOrDb, tableName) ?? [];
        (tableData, var dataKeys) = MergeScriptHelper.AlignContent(tableData, isXml, false, declaredColumns, false, Platform.PostgreSQL, tableName, columns.Select(c => c.Name).ToList());
        keyColumns = MergeScriptHelper.MarkNullableKeys(Platform.PostgreSQL, keyColumns, columns);
        MergeScriptHelper.AddNullKeys(Platform.PostgreSQL, dataKeys, keyColumns, columns);
        var matchColumns = helper.GetMatchColumns(keyColumns, columns);
        if (dataKeys != null) columns = columns.Where(c => dataKeys.Contains(c.Name)).ToList();
        deferredSet.RemoveWhere(d => !columns.Exists(c => deferredSet.Comparer.Equals(c.Name, d)));
        if (fill && deferredSet.Count == 0) return "";
        var insertColumns = helper.GetInsertColumns(cmd, schemaOrDb, tableName, dataKeys);
        MergeScriptHelper.RefuseSridClash(Platform.PostgreSQL, columns, isXml ? MergeScriptHelper.GetXmlDataKeys(tableData) : MergeScriptHelper.GetJsonDataKeys(tableData));
        MergeScriptHelper.RefuseOffsets(Platform.PostgreSQL, tableData, isXml, columns);
        // B1: the row source is the only thing that differs by encoding — see BuildDeferredXmlColumnsPostgreSql.
        var jsonSelectColumns = isXml ? null : BuildDeferredJsonColumnsPostgreSql(columns, asNull);
        var xmlColumnList = isXml ? BuildDeferredXmlColumnsPostgreSql(columns, asNull) : null;
        var xmlColumnExprs = isXml ? BuildDeferredXmlColumnExpressionsPostgreSql(columns, asNull) : null;

        var legacyUpsert = MergeScriptHelper.UpsertsWithoutMergePostgreSql(pgServerVersionNum, disableRules);
        var switchesOff = MergeScriptHelper.SwitchesOffPostgreSql(target, updateDescendents, disableTriggers, disableRules);
        var only = updateDescendents ? "" : "ONLY ";
        var sb = new StringBuilder();

        var tag = MergeScriptHelper.PostgreSqlDataBlockTag(tableData);
        sb.AppendLine(CultureInfo.InvariantCulture, $"DO {tag}");
        sb.AppendLine("DECLARE");
        // Only the JSON path needs a PL/pgSQL variable — xmltable() takes the payload as a literal argument.
        if (!isXml) sb.AppendLine(CultureInfo.InvariantCulture, $"  v_json JSON = '{tableData?.Replace("'", "''")}';");
        sb.AppendLine("  nextval BIGINT;");
        if (switchesOff.Length > 0) sb.AppendLine("  back_on TEXT;");
        sb.AppendLine("BEGIN");
        if (switchesOff.Length > 0) sb.AppendLine(switchesOff);
        string Same(Func<string, bool> compared) =>
            MergeScriptHelper.SameValuesPostgreSql(cmd, schemaOrDb, tableName, [.. columns.Select(c => c.Name).Where(n => !KeyNames(keyColumns, Platform.PostgreSQL).Contains(n) && compared(n))]);

        var xmlRowSource = isXml
            ? $@"SELECT {xmlColumnExprs} FROM xmltable('/rows/row' PASSING XMLPARSE(DOCUMENT '{tableData?.Replace("'", "''")}')
             COLUMNS {xmlColumnList}) AS ""x"""
            : null;

        var source = isXml
            ? $"({xmlRowSource}) AS \"Source\""
            : $"(WITH my_tables(arr) AS (VALUES(v_json::JSON))\n          SELECT {jsonSelectColumns}\n            FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem) AS \"Source\"";
        if (addedRows != null && step is Step.Add or Step.NoteKeys)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"DROP TABLE IF EXISTS {PgAdded(addedRows)};");
            sb.AppendLine(CultureInfo.InvariantCulture, $"CREATE TEMP TABLE {MergeScriptHelper.PgQuote(addedRows)} AS SELECT {string.Join(", ", KeyNames(keyColumns, Platform.PostgreSQL).Select(k => $"\"Source\".{MergeScriptHelper.PgQuote(k)}"))}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"  FROM {source}");
            sb.AppendLine(CultureInfo.InvariantCulture, $" WHERE NOT EXISTS (SELECT 1 FROM {only}{target} AS \"Target\" WHERE {matchColumns});");
        }

        if (fill)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"UPDATE {only}{target} AS \"Target\" SET {string.Join(", ", deferredSet.Select(c => $"{MergeScriptHelper.PgQuote(c)} = \"Source\".{MergeScriptHelper.PgQuote(c)}"))}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"  FROM {source}");
            sb.AppendLine(CultureInfo.InvariantCulture, $" WHERE {matchColumns} AND ({string.Join(" OR ", deferredSet.Select(c => $"\"Source\".{MergeScriptHelper.PgQuote(c)} IS NOT NULL"))})");
            if (step == Step.FillByAllValues) sb.AppendLine(CultureInfo.InvariantCulture, $"   AND {Same(n => !deferredSet.Contains(n))}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"   AND EXISTS (SELECT 1 FROM {PgAdded(addedRows)} AS \"Source\" WHERE {matchColumns});");
            if (step == Step.FillByAllValues)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"IF EXISTS (SELECT 1 FROM {source} WHERE EXISTS (SELECT 1 FROM {PgAdded(addedRows)} AS \"Target\" WHERE {matchColumns})");
                sb.AppendLine(CultureInfo.InvariantCulture, $"   AND NOT EXISTS (SELECT 1 FROM {only}{target} AS \"Target\" WHERE {matchColumns} AND {Same(_ => true)})) THEN");
                sb.AppendLine(CultureInfo.InvariantCulture, $"  RAISE EXCEPTION 'two rows of the data would change the same row of {target.Replace("'", "''").Replace("%", "%%")}' USING ERRCODE = '21000';");
                sb.AppendLine("END IF;");
            }
        }
        else if (step == Step.NoteKeys) { }
        else if (legacyUpsert || step == Step.AddNoted)
        {
            var overriding = "";
            if (!string.IsNullOrEmpty(identAndSeq))
            {
                var parts = identAndSeq.Split('=');
                if (parts.Length >= 3) overriding = $" OVERRIDING {parts[2]} VALUE";
            }
            // Insert-only, MERGE-free: INSERT ... WHERE NOT EXISTS, keyed on the NULL-safe match predicate
            // (handles '*' nullable keys, needs no unique constraint). ONLY is not valid on INSERT so it
            // is omitted on the target; the NOT EXISTS check honors it.
            var selectExprs = string.Join(", ", Identifier.SplitDelimitedList(insertColumns, Platform.PostgreSQL).Select(c => $"\"Source\".{c}"));
            sb.AppendLine(CultureInfo.InvariantCulture, $"INSERT INTO {target} (");
            sb.AppendLine(CultureInfo.InvariantCulture, $" {insertColumns}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"   ){overriding}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"  SELECT {selectExprs}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    FROM {source}");
            sb.AppendLine(step == Step.AddNoted
                ? $"   WHERE EXISTS (SELECT 1 FROM {PgAdded(addedRows)} AS \"Target\" WHERE {matchColumns});"
                : $"   WHERE NOT EXISTS (SELECT 1 FROM {only}{target} AS \"Target\" WHERE {matchColumns});");
        }
        else
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"MERGE INTO {only}{target} AS \"Target\"");
            sb.AppendLine("USING (");
            if (isXml)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    {xmlRowSource}");
            }
            else
            {
                sb.AppendLine("    WITH my_tables(arr) AS (VALUES(v_json::JSON))");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    SELECT {jsonSelectColumns}");
                sb.AppendLine("      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem");
            }
            sb.AppendLine(") AS \"Source\"");
            sb.AppendLine(CultureInfo.InvariantCulture, $"ON {matchColumns}");
            sb.AppendLine();
            sb.AppendLine(" WHEN NOT MATCHED THEN");
            sb.AppendLine("   INSERT (");
            sb.AppendLine(CultureInfo.InvariantCulture, $" {insertColumns}");

            if (!string.IsNullOrEmpty(identAndSeq))
            {
                var parts = identAndSeq.Split('=');
                if (parts.Length >= 3)
                    sb.AppendLine(CultureInfo.InvariantCulture, $"   ) OVERRIDING {parts[2]} VALUE");
                else
                    sb.AppendLine("   )");
            }
            else
            {
                sb.AppendLine("   )");
            }

            sb.AppendLine("  VALUES (");
            if (insertColumns != null)
            {
                sb.AppendLine(string.Join(",\n", Identifier.SplitDelimitedList(insertColumns, Platform.PostgreSQL)
                    .Select(c => $"        \"Source\".{c}")));
            }
            sb.AppendLine("   )");
            sb.AppendLine(" ;");
        }

        if (switchesOff.Length > 0) sb.AppendLine(MergeScriptHelper.SwitchesOnPostgreSql());

        if (!string.IsNullOrEmpty(identAndSeq))
        {
            var parts = identAndSeq.Split('=');
            if (parts.Length >= 2)
                sb.AppendLine(MergeScriptHelper.PostgreSqlAdvanceSequence($"'{parts[1].Replace("'", "''")}'", parts[0], target));
        }

        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"END {tag} LANGUAGE plpgsql;");

        return sb.ToString();
    }

    private static string BuildDeferredJsonColumnsPostgreSql(List<MergeColumnInfo> columns, HashSet<string> deferredSet)
    {
        if (columns == null || columns.Count == 0) return "*";

        return string.Join(",\n           ", columns.Select(c =>
        {
            if (deferredSet.Contains(c.Name))
                return $"CAST(NULL AS {c.JsonParseType}) AS {MergeScriptHelper.PgQuote(c.Name)}";
            // The main path's transforms, on the JSON value: the geometry with its SRID companion and through the schema
            // PostGIS lives in, the array and "char" forms. This path had drifted to a bare ST_GeomFromText (SRID 0,
            // and "function does not exist" off the search_path) and no array or "char" handling.
            var raw = $"(elem ->> '{c.Name.Replace("'", "''")}')";
            if (c.IsGeometry)
                return $"{MergeScriptHelper.TypeSchemaPrefix(c.JsonParseType)}ST_GeomFromText({raw}, COALESCE(NULLIF(elem ->> '{(c.Name + ".STSrid").Replace("'", "''")}', '')::int, 0)) AS {MergeScriptHelper.PgQuote(c.Name)}";
            if (c.IsBinary)
                return $"decode({raw}, 'base64') AS {MergeScriptHelper.PgQuote(c.Name)}";
            if (c.DataType.StartsWith("_", StringComparison.Ordinal))
                return $"CASE WHEN LEFT({raw}, 1) IN ('{{', '[') THEN {raw}::{c.JsonParseType} " +
                       $"ELSE STRING_TO_ARRAY({raw}, '*,*', '*NULL_VALUE_REPRESENTATION*')::{c.JsonParseType} END AS {MergeScriptHelper.PgQuote(c.Name)}";
            if (c.DataType == "char")
                return $"CASE WHEN {raw} ~ '^-[0-9]+$' THEN ({raw}::int)::\"char\" ELSE {raw}::\"char\" END AS {MergeScriptHelper.PgQuote(c.Name)}";
            if (c.DataType is "json" or "jsonb")
                return $"{MergeScriptHelper.JsonValuePostgreSql(c)} AS {MergeScriptHelper.PgQuote(c.Name)}";
            return $"{raw}::{c.JsonParseType} AS {MergeScriptHelper.PgQuote(c.Name)}";
        }));
    }

    // B1: xmltable()'s COLUMNS list for the deferred pass. A deferred column's PATH is the literal string
    // 'NULL' — an XPath that never matches a node — so xmltable emits SQL NULL typed as the real column
    // type directly, without needing the JSON path's outer CAST(NULL AS type) wrapper. A non-deferred
    // geometry/bytea/array column (MergeScriptHelper.RequiresXmlColumnTransformPostgreSql) is extracted as
    // text instead — its real type is applied in the wrapping SELECT
    // (BuildDeferredXmlColumnExpressionsPostgreSql), same as the direct MERGE path, so the two cannot drift.
    private static string BuildDeferredXmlColumnsPostgreSql(List<MergeColumnInfo> columns, HashSet<string> deferredSet)
    {
        if (columns == null || columns.Count == 0) return "*";

        return string.Join(",\n         ", columns.Select(c =>
            deferredSet.Contains(c.Name)
                ? $"{MergeScriptHelper.PgQuote(c.Name)} {c.JsonParseType} PATH 'NULL'"
                : MergeScriptHelper.BuildXmlColumnsPostgreSql([c])));
    }

    // B1: the outer SELECT list wrapping xmltable() for the deferred pass. A deferred column is already
    // correctly typed (NULL cast to its real type) by BuildDeferredXmlColumnsPostgreSql's PATH 'NULL' form
    // and just passes through; a non-deferred column reuses
    // MergeScriptHelper.BuildXmlColumnExpressionPostgreSql — the same classification and expressions
    // (ST_GeomFromText / decode base64 / STRING_TO_ARRAY) the direct MERGE path applies.
    private static string BuildDeferredXmlColumnExpressionsPostgreSql(List<MergeColumnInfo> columns, HashSet<string> deferredSet)
    {
        if (columns == null || columns.Count == 0) return "*";

        return string.Join(",\n         ", columns.Select(c =>
            deferredSet.Contains(c.Name)
                ? $"\"x\".{MergeScriptHelper.PgQuote(c.Name)} AS {MergeScriptHelper.PgQuote(c.Name)}"
                : $"{MergeScriptHelper.BuildXmlColumnExpressionPostgreSql(c, "x")} AS {MergeScriptHelper.PgQuote(c.Name)}"));
    }

    #endregion

    #region MySQL

    // Built from the single-pass builder's own pieces -- the same column read, row source and per-column
    // expressions -- so a column type handled there is handled here. This path kept a copy of its own, which
    // read DATETIME/TIME without their fraction, passed BIT as text, dropped a geometry's SRID and did not
    // escape backslashes in the payload.
    private static string BuildMySql(IDbCommand cmd, string schemaOrDb, string tableName, string tableData,
        List<string> deferredColumns, string keyColumns, string addedRows = null, Step step = Step.Add, string declaredColumns = null, bool fromXml = false)
    {
        var db = Identifier.Unwrap(schemaOrDb.Trim(), Platform.MySQL);
        var table = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);
        var deferredSet = new HashSet<string>(deferredColumns.Select(c => Identifier.Unwrap(c.Trim(), Platform.MySQL)), StringComparer.OrdinalIgnoreCase);

        var fill = step is Step.Fill or Step.FillByAllValues;
        // DeferredMergeBuilder is integration-only (no mocked unit tests), so detecting from the live command
        // is safe here.
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT SchemaSmith_ServerVersionNum()";
        var serverVersionNum = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        // The row source and its chunking go by the shred the target can use; the payload's decimals and escapes by the engine.
        var versionNum = MergeScriptHelper.RowSourceVersionNumMySql(cmd, serverVersionNum);

        var columns = MergeScriptHelper.GetColumnInfoMySql(cmd, db, table, excludeAutoIncrement: false);
        if (columns.Count == 0)
            throw new InvalidOperationException($"No columns found for table `{db}`.`{table}`.");
        (tableData, var dataKeys) = MergeScriptHelper.AlignContent(tableData, false, false, declaredColumns, false, Platform.MySQL, tableName, columns.Select(c => c.Name).ToList());
        if (fromXml) MergeScriptHelper.AddNullKeysMySql(dataKeys, keyColumns, columns);
        if (dataKeys != null) columns = columns.Where(c => dataKeys.Contains(c.Name)).ToList();
        deferredSet.RemoveWhere(d => !columns.Exists(c => deferredSet.Comparer.Equals(c.Name, d)));
        if (fill && deferredSet.Count == 0) return "";
        MergeScriptHelper.RefuseSridClash(Platform.MySQL, columns.Select(c => (c.Name, MergeScriptHelper.IsGeometryTypeMySql(c.DataType))).ToList(), MergeScriptHelper.GetJsonDataKeys(tableData));

        (tableData, columns) = MergeScriptHelper.TimesInUtcMySql(tableData, columns, () => MergeScriptHelper.ServerVersionMySql(cmd));
        var jsonSource = MergeScriptHelper.BuildJsonRowSourceMySql(columns, versionNum, MergeScriptHelper.JsonTableMisreadsScalarsMySql(cmd, versionNum));
        tableData = MergeScriptHelper.DecodeSurrogateEscapesMySql(MergeScriptHelper.QuoteInexactNumbersMySql(
            MergeScriptHelper.StringifyStructuredTextValuesMySql(tableData, columns), serverVersionNum, columns), serverVersionNum);

        // Pass 1 only adds the rows the table lacks; pass 2 merges every row, this time with the deferred columns.
        var keysInData = MergeScriptHelper.KeysInDataMySql(cmd, db, table, keyColumns, columns);
        var merge = new MergeScriptHelper.RowMergeMySql(db, table, columns, jsonSource, keysInData, portableCollation: false,
            hasTextTwins: MergeScriptHelper.MySqlFamilyHasJsonTable(versionNum) && MergeScriptHelper.IsMariaDbVersionNum(serverVersionNum), isMariaDb: MergeScriptHelper.IsMariaDbVersionNum(serverVersionNum),
            indexes: MergeScriptHelper.IndexesOnMySql(cmd, db, table, keysInData, columns, serverVersionNum), sendsNullKeys: MergeScriptHelper.LacksAKey(tableData, keysInData));
        if (addedRows != null && !merge.HasKey)
            throw new InvalidOperationException($"`{db}`.`{table}` references rows that are delivered with it, so its rows are added first and the references " +
                                                "filled after, which needs a key to find them by, and neither the table nor the data has one. Set MatchColumns.");
        var sb = new StringBuilder();
        // The pre-10.6 shred is quadratic in payload size (see MergeScriptHelper.MariaDbShredChunkRows),
        // and this two-pass FK path shreds the same payload, so it needs the same slicing.
        var chunked = MergeScriptHelper.TryChunkMySqlPayload(
            MergeScriptHelper.MySqlFamilyHasJsonTable(versionNum), tokenizeScripts: false, tableData, out var payloadRows);
        var payloads = chunked
            ? Enumerable.Range(0, (payloadRows.Count + MergeScriptHelper.MariaDbShredChunkRows - 1) / MergeScriptHelper.MariaDbShredChunkRows)
                .Select(n => MergeScriptHelper.JsonArrayOf(payloadRows.Skip(n * MergeScriptHelper.MariaDbShredChunkRows).Take(MergeScriptHelper.MariaDbShredChunkRows)))
            : new[] { tableData };

        // Of two new rows of one key in different chunks, the second was skipped: the first was in the table by then. So every
        // chunk notes its new keys before the first one is inserted.
        var noted = addedRows ?? (chunked && !fill && merge.HasKey ? NotedKeys : null);
        if (noted != null && step is Step.Add or Step.NoteKeys) sb.Append(merge.CreateKeyTable(noted));
        void EachPayload(string statements)
        {
            foreach (var payload in payloads)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"SET @json_data = '{MergeScriptHelper.EscapeMySqlPayload(payload)}';");
                sb.AppendLine();
                sb.Append(statements);
                if (chunked) sb.AppendLine();
            }
        }
        if (step == Step.NoteKeys) EachPayload(merge.KeepNewKeys(noted));
        else if (step == Step.AddNoted) EachPayload(merge.InsertNoted(deferredSet, noted));
        else if (fill)
        {
            EachPayload(merge.FillAdded(deferredSet, addedRows, step == Step.FillByAllValues));
            if (step == Step.Fill) return sb.ToString();
            sb.AppendLine(CultureInfo.InvariantCulture, $"SET {MergeScriptHelper.RowMergeMySql.KeysToRefuse} = 0;");
            EachPayload(merge.CountNotFilled(addedRows));
            sb.Append(MergeScriptHelper.RowMergeMySql.RefuseNotFilled(addedRows));
        }
        else if (!chunked || noted == null) EachPayload((noted == null ? "" : merge.KeepNewKeys(noted)) + merge.Insert(deferredSet));
        else
        {
            EachPayload(merge.KeepNewKeys(noted));
            EachPayload(merge.InsertNoted(deferredSet, noted));
        }
        if (noted == NotedKeys) sb.AppendLine(CultureInfo.InvariantCulture, $"DROP TEMPORARY TABLE `{NotedKeys}`;");
        return sb.ToString();
    }

    #endregion
}
