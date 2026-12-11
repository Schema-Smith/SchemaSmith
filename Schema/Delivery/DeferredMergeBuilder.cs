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
    public static string Build(IMergeScriptHelper helper, IDbCommand cmd, string platform,
        string schemaOrDb, string tableName, string tableData, string keyColumns,
        bool disableTriggers, List<string> deferredColumns,
        bool disableRules = false, bool updateDescendents = false, int pgServerVersionNum = 0,
        string contentEncoding = "Json", bool insertMissingOnly = false)
    {
        var isXml = string.Equals(contentEncoding, "Xml", StringComparison.OrdinalIgnoreCase);
        // As MergeScriptHelper.BuildMergeScript does: an object or array value arrives compact (#567).
        if (!isXml) tableData = JsonText.Minify(tableData);

        if (platform.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
            return BuildSqlServer(helper, cmd, schemaOrDb, tableName, tableData, keyColumns, disableTriggers, deferredColumns, isXml);
        if (platform.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase))
            return BuildPostgreSql(helper, cmd, schemaOrDb, tableName, tableData, keyColumns, disableTriggers, deferredColumns, disableRules, updateDescendents, pgServerVersionNum, isXml);
        if (platform.Equals("MySQL", StringComparison.OrdinalIgnoreCase))
        {
            // B3: MySQL/MariaDB reject dynamic XPath outright, so an Xml-encoded deferred pass is
            // converted to JSON once, up front, and shredded through the same unchanged JSON row source
            // BuildMySql already uses for a hand-authored JSON payload.
            var mySqlTableData = isXml ? MergeScriptHelper.XmlPayloadToJson(tableData) : tableData;
            return BuildMySql(cmd, schemaOrDb, tableName, mySqlTableData, deferredColumns, keyColumns, insertMissingOnly);
        }

        throw new ArgumentException($"Unsupported platform: {platform}", nameof(platform));
    }

    #region SQL Server

    private static string SqlQuote(string name) => $"[{Identifier.EscapeDelimited(name, Platform.SqlServer)}]";

    private static string BuildSqlServer(IMergeScriptHelper helper, IDbCommand cmd,
        string schemaOrDb, string tableName, string tableData, string keyColumns,
        bool disableTriggers, List<string> deferredColumns, bool isXml = false)
    {
        var schema = Identifier.Unwrap(schemaOrDb.Trim(), Platform.SqlServer);
        var table = Identifier.Unwrap(tableName.Trim(), Platform.SqlServer);
        var target = $"[{Identifier.EscapeDelimited(schema, Platform.SqlServer)}].[{Identifier.EscapeDelimited(table, Platform.SqlServer)}]";
        var deferredSet = new HashSet<string>(deferredColumns.Select(c => Identifier.Unwrap(c.Trim(), Platform.SqlServer)), StringComparer.InvariantCultureIgnoreCase);

        var matchColumns = helper.GetMatchColumns(keyColumns);
        var insertColumns = helper.GetInsertColumns(cmd, schemaOrDb, tableName);
        var identityInsert = helper.NeedsIdentityInsert(cmd, schemaOrDb, tableName);

        var columns = helper.GetColumnMetadata(cmd, schemaOrDb, tableName);
        // An insert-only pass, written as INSERT ... WHERE NOT EXISTS rather than MERGE: SQL Server refuses MERGE on a
        // memory-optimized table and on an append-only ledger table, which the first pass delivers without one. A
        // memory-optimized table needs the SNAPSHOT hint to be read inside an explicit transaction.
        var hint = (MergeScriptHelper.SqlServerTargetFlags(cmd, schema, table) & 2) != 0 ? " WITH (SNAPSHOT)" : "";

        var sb = new StringBuilder();
        // XML data type methods (.nodes()/.value()) require QUOTED_IDENTIFIER ON; emit it so the script is
        // self-sufficient regardless of the executing session's setting (verified on SQL Server 2008 R2).
        if (isXml) sb.AppendLine("SET QUOTED_IDENTIFIER ON;").AppendLine();
        sb.AppendLine(isXml
            ? $"DECLARE @v_xml XML = N'{MergeScriptHelper.SqlServerDataLiteralBody(tableData, true)}';"
            : $"DECLARE @v_json NVARCHAR(MAX) = N'{MergeScriptHelper.SqlServerDataLiteralBody(tableData, false)}';");
        sb.AppendLine();
        if (disableTriggers) sb.AppendLine(CultureInfo.InvariantCulture, $"ALTER TABLE {target} DISABLE TRIGGER ALL;");
        if (identityInsert) sb.AppendLine(CultureInfo.InvariantCulture, $"SET IDENTITY_INSERT {target} ON;");
        sb.AppendLine(CultureInfo.InvariantCulture, $"INSERT INTO {target} (");
        sb.AppendLine(CultureInfo.InvariantCulture, $" {insertColumns}");
        sb.AppendLine(")");
        sb.AppendLine("SELECT");
        sb.AppendLine(string.Join(",\r\n", Identifier.SplitDelimitedList(insertColumns, Platform.SqlServer).Select(c => $"        Source.{c}")));
        sb.AppendLine("  FROM (");
        if (isXml)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  SELECT {BuildDeferredXmlSelectColumnsSqlServer(columns, deferredSet)}");
            sb.AppendLine("    FROM @v_xml.nodes('/rows/row') AS Src(n)");
        }
        else
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  SELECT {BuildDeferredSelectColumnsSqlServer(columns, deferredSet)}");
            sb.AppendLine("    FROM OPENJSON(@v_json)");
            sb.AppendLine("    WITH (");
            sb.AppendLine(CultureInfo.InvariantCulture, $"{helper.GetJsonColumnDefinitions(cmd, schemaOrDb, tableName)}");
            sb.AppendLine("    )");
        }
        sb.AppendLine(") AS Source");
        sb.AppendLine(CultureInfo.InvariantCulture, $" WHERE NOT EXISTS (SELECT 1 FROM {target} AS Target{hint} WHERE {matchColumns});");
        if (identityInsert) sb.AppendLine(CultureInfo.InvariantCulture, $"SET IDENTITY_INSERT {target} OFF;");
        if (disableTriggers) sb.AppendLine(CultureInfo.InvariantCulture, $"ALTER TABLE {target} ENABLE TRIGGER ALL;");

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
            if (MergeScriptHelper.IsSqlServerCharacterType(c.DataType))
                return $"COALESCE({SqlQuote(c.Name)}, {SqlQuote(c.Name + MergeScriptHelper.AsJsonSuffix)}) AS {SqlQuote(c.Name)}";
            return $"{SqlQuote(c.Name)}";
        }));
    }

    // B1: XML-shred twin of BuildDeferredSelectColumnsSqlServer — shreds the <c n="Col">value</c> delivery
    // shape with .value() instead of reading OPENJSON WITH columns, keeping the deferred-FK NULLing and the
    // per-type handling (geometry WKT+SRID, binary base64, xml as NVARCHAR(MAX)) identical.
    private static string BuildDeferredXmlSelectColumnsSqlServer(List<MergeColumnInfo> columns, HashSet<string> deferredSet)
    {
        if (columns == null || columns.Count == 0) return "*";

        static string Node(string name) => $"({MergeScriptHelper.XPathNode(name)})[1]";

        return string.Join(",", columns.Select(c =>
        {
            if (deferredSet.Contains(c.Name))
                return $"CAST(NULL AS {c.JsonParseType}) AS {SqlQuote(c.Name)}";
            if (c.IsGeometry)
                return $"{c.DataType.ToLowerInvariant()}::STGeomFromText(Src.n.value(N'{Node(c.Name)}','NVARCHAR(4000)'), COALESCE(Src.n.value(N'{Node(c.Name + ".STSrid")}','INT'), {MergeScriptHelper.DefaultSridSqlServer(c.DataType)})) AS {SqlQuote(c.Name)}";
            if (c.IsBinary)
                return $"Src.n.value(N'xs:base64Binary({Node(c.Name)})','{c.JsonParseType}') AS {SqlQuote(c.Name)}";
            if (c.IsXml)
                return $"Src.n.value(N'{Node(c.Name)}','NVARCHAR(MAX)') AS {SqlQuote(c.Name)}";
            return $"Src.n.value(N'{Node(c.Name)}','{c.JsonParseType}') AS {SqlQuote(c.Name)}";
        }));
    }

    #endregion

    #region PostgreSQL

    private static string BuildPostgreSql(IMergeScriptHelper helper, IDbCommand cmd,
        string schemaOrDb, string tableName, string tableData, string keyColumns,
        bool disableTriggers, List<string> deferredColumns,
        bool disableRules, bool updateDescendents, int pgServerVersionNum = 0, bool isXml = false)
    {
        var schema = Identifier.Unwrap(schemaOrDb.Trim(), Platform.PostgreSQL);
        var table = Identifier.Unwrap(tableName.Trim(), Platform.PostgreSQL);
        var target = $"{MergeScriptHelper.PgQuote(schema)}.{MergeScriptHelper.PgQuote(table)}";
        var deferredSet = new HashSet<string>(deferredColumns.Select(c => Identifier.Unwrap(c.Trim(), Platform.PostgreSQL)), StringComparer.InvariantCultureIgnoreCase);

        var matchColumns = helper.GetMatchColumns(keyColumns);
        var insertColumns = helper.GetInsertColumns(cmd, schemaOrDb, tableName);
        var identAndSeq = helper.GetIdentitySequence(cmd, schemaOrDb, tableName);

        var columns = helper.GetColumnMetadata(cmd, schemaOrDb, tableName);
        // B1: the row source is the only thing that differs by encoding — see BuildDeferredXmlColumnsPostgreSql.
        var jsonSelectColumns = isXml ? null : BuildDeferredJsonColumnsPostgreSql(columns, deferredSet);
        var xmlColumnList = isXml ? BuildDeferredXmlColumnsPostgreSql(columns, deferredSet) : null;
        var xmlColumnExprs = isXml ? BuildDeferredXmlColumnExpressionsPostgreSql(columns, deferredSet) : null;

        var (disableRuleStmts, enableRuleStmts) = disableRules
            ? helper.GetRuleStatements(cmd, schemaOrDb, tableName, updateDescendents)
            : ((string)null, (string)null);

        // PostgreSQL MERGE is a v15 feature; below 15 the (insert-only) deferred pass is emitted as
        // INSERT ... ON CONFLICT DO NOTHING instead.
        var legacyUpsert = pgServerVersionNum != 0 && pgServerVersionNum < 15;
        var only = updateDescendents ? "" : "ONLY ";
        var sb = new StringBuilder();

        if (!string.IsNullOrEmpty(disableRuleStmts)) sb.AppendLine(disableRuleStmts);
        var tag = MergeScriptHelper.PostgreSqlDataBlockTag(tableData);
        sb.AppendLine(CultureInfo.InvariantCulture, $"DO {tag}");
        sb.AppendLine("DECLARE");
        // Only the JSON path needs a PL/pgSQL variable — xmltable() takes the payload as a literal argument.
        if (!isXml) sb.AppendLine(CultureInfo.InvariantCulture, $"  v_json JSON = '{tableData?.Replace("'", "''")}';");
        sb.AppendLine("  nextval BIGINT;");
        sb.AppendLine("BEGIN");
        // ONLY belongs BEFORE the table name on ALTER TABLE (matching DELETE FROM ONLY elsewhere).
        if (disableTriggers) sb.AppendLine(CultureInfo.InvariantCulture, $"ALTER TABLE {only}{target} DISABLE TRIGGER ALL;");

        var xmlRowSource = isXml
            ? $@"SELECT {xmlColumnExprs} FROM xmltable('/rows/row' PASSING XMLPARSE(DOCUMENT '{tableData?.Replace("'", "''")}')
             COLUMNS {xmlColumnList}) AS ""x"""
            : null;

        if (legacyUpsert)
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
            if (isXml)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    FROM ({xmlRowSource}) AS \"Source\"");
            }
            else
            {
                sb.AppendLine("    FROM (WITH my_tables(arr) AS (VALUES(v_json::JSON))");
                sb.AppendLine(CultureInfo.InvariantCulture, $"          SELECT {jsonSelectColumns}");
                sb.AppendLine("            FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem) AS \"Source\"");
            }
            sb.AppendLine(CultureInfo.InvariantCulture, $"   WHERE NOT EXISTS (SELECT 1 FROM {only}{target} AS \"Target\" WHERE {matchColumns});");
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

        if (disableTriggers) sb.AppendLine(CultureInfo.InvariantCulture, $"ALTER TABLE {only}{target} ENABLE TRIGGER ALL;");

        if (!string.IsNullOrEmpty(identAndSeq))
        {
            var parts = identAndSeq.Split('=');
            if (parts.Length >= 2)
                sb.AppendLine(MergeScriptHelper.PostgreSqlAdvanceSequence($"'{parts[1].Replace("'", "''")}'", parts[0], target));
        }

        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"END {tag} LANGUAGE plpgsql;");
        if (!string.IsNullOrEmpty(enableRuleStmts)) sb.AppendLine(enableRuleStmts);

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
                : MergeScriptHelper.RequiresXmlColumnTransformPostgreSql(c)
                    ? $"{MergeScriptHelper.PgQuote(c.Name)} text PATH '{MergeScriptHelper.XPathNode(c.Name)}'"
                    : $"{MergeScriptHelper.PgQuote(c.Name)} {c.JsonParseType} PATH '{MergeScriptHelper.XPathNode(c.Name)}'"));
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
        List<string> deferredColumns, string keyColumns = null, bool insertMissingOnly = false)
    {
        var db = Identifier.Unwrap(schemaOrDb.Trim(), Platform.MySQL);
        var table = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);
        var deferredSet = new HashSet<string>(deferredColumns.Select(c => Identifier.Unwrap(c.Trim(), Platform.MySQL)), StringComparer.OrdinalIgnoreCase);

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

        var columnList = string.Join(", ", columns.Select(c => $"{MergeScriptHelper.MyQuote(c.Name)}"));
        var selectExpressions = string.Join(", ", columns.Select(c =>
            deferredSet.Contains(c.Name) ? "NULL" : MergeScriptHelper.BuildSingleSelectExpressionMySql(c)));
        var jsonSource = MergeScriptHelper.BuildJsonRowSourceMySql(columns, versionNum, MergeScriptHelper.JsonTableMisreadsScalarsMySql(cmd, versionNum));
        tableData = MergeScriptHelper.DecodeSurrogateEscapesMySql(MergeScriptHelper.QuoteDecimalNumbersMySql(
            MergeScriptHelper.StringifyStructuredTextValuesMySql(tableData, columns), serverVersionNum, columns), serverVersionNum);

        var updateCols = columns.Where(c => !c.IsAutoIncrement).Select(c =>
            deferredSet.Contains(c.Name) ? $"{MergeScriptHelper.MyQuote(c.Name)} = NULL" : $"{MergeScriptHelper.MyQuote(c.Name)} = VALUES({MergeScriptHelper.MyQuote(c.Name)})");
        var onDuplicate = $"ON DUPLICATE KEY UPDATE {string.Join(", ", updateCols)};";

        // A row whose *-key is NULL is not found by ON DUPLICATE KEY UPDATE; it is left for the main merge, which matches it.
        var nullKeys = MergeScriptHelper.NullKeyMatchMySql.For(cmd, db, table, jsonSource, keyColumns);
        var sb = new StringBuilder();

        // The pre-10.6 shred is quadratic in payload size (see MergeScriptHelper.MariaDbShredChunkRows),
        // and this two-pass FK path shreds the same payload, so it needs the same slicing. No delete half to
        // worry about: pass 1 only inserts, so every chunk is independent.
        var chunked = MergeScriptHelper.TryChunkMySqlPayload(
            MergeScriptHelper.MySqlFamilyHasJsonTable(versionNum), tokenizeScripts: false, tableData, out var payloadRows);
        var payloads = chunked
            ? Enumerable.Range(0, (payloadRows.Count + MergeScriptHelper.MariaDbShredChunkRows - 1) / MergeScriptHelper.MariaDbShredChunkRows)
                .Select(n => MergeScriptHelper.JsonArrayOf(payloadRows.Skip(n * MergeScriptHelper.MariaDbShredChunkRows).Take(MergeScriptHelper.MariaDbShredChunkRows)))
            : new[] { tableData };

        foreach (var payload in payloads)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"SET @json_data = '{MergeScriptHelper.EscapeMySqlPayload(payload)}';");
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"INSERT INTO {MergeScriptHelper.MyQuote(db)}.{MergeScriptHelper.MyQuote(table)} ({columnList})");
            sb.AppendLine(CultureInfo.InvariantCulture, $"SELECT {selectExpressions}");
            var missingRowsFilter = insertMissingOnly ? MergeScriptHelper.BuildMissingRowsFilterMySql(db, table, columns, keyColumns) : null;
            sb.AppendLine(CultureInfo.InvariantCulture, $"FROM {(missingRowsFilter != null ? jsonSource : nullKeys.WhereNotMatched(jsonSource))}");
            sb.AppendLine(missingRowsFilter != null ? missingRowsFilter + ";" : onDuplicate);
            if (chunked) sb.AppendLine();
        }
        return sb.ToString();
    }

    #endregion
}
