// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Text.RegularExpressions;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// The ordinary columns a package makes computed (generated on PostgreSQL) that the modified-tables step could not replace
/// yet, and the object scripts that must wait for them.
/// </summary>
internal static class ColumnsStillToReplace
{
    internal const string SqlServer = """
        SELECT OBJECT_NAME(sc.[object_id]), sc.[name], c.[ComputedExpression]
          FROM #Columns c
          JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName]) AND QUOTENAME(sc.[name]) = c.[ColumnName] COLLATE DATABASE_DEFAULT
         WHERE RTRIM(ISNULL(c.[ComputedExpression], '')) <> '' AND sc.is_computed = 0
        """;

    internal const string PostgreSql = """
        SELECT c."TableName"::TEXT, c."Name"::TEXT, c."GenerationExpression"::TEXT
          FROM temp_columns c
          JOIN pg_attribute a ON a.attrelid = to_regclass("SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName"))
                             AND a.attname = c."Name" AND a.attnum > 0 AND NOT a.attisdropped
         WHERE c."Generated" = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> '' AND a.attgenerated = ''
           AND NOT (c."Virtual" AND "SchemaSmith"."ServerVersionNum"() < 18)
        """;

    internal const string PostgreSqlReaders = """
        SELECT DISTINCT r."Schema", r."Name"
          FROM temp_columns c
          JOIN pg_attribute a ON a.attrelid = to_regclass("SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName"))
                             AND a.attname = c."Name" AND a.attnum > 0 AND NOT a.attisdropped
          CROSS JOIN LATERAL "SchemaSmith"."ColumnReaders"(c."TableSchema", c."TableName", c."Name") r
         WHERE c."Generated" = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> '' AND a.attgenerated = ''
           AND NOT (c."Virtual" AND "SchemaSmith"."ServerVersionNum"() < 18)
           AND r."Kind" IN ('view', 'function', 'procedure')
        """;

    private static readonly Regex AllColumns = new(@"(\bSELECT\s+((ALL|DISTINCT)\s+)?|[.,]\s*)\*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Whether a script reads one of the columns, by its text: it names the table and the column, or is a view that takes
    /// every column. The function an expression calls is never one, because the replacement waits for it.
    /// </summary>
    internal static bool IsReadBy(SqlScript script, Platform platform, IReadOnlyList<(string Table, string Column, string Expression)> columns, out string column)
    {
        column = null;
        if (columns.Count == 0) return false;
        var text = string.Join("\n", script.Batches);
        var identity = ModuleScriptIdentity.Parse(script.Batches, platform);
        foreach (var c in columns)
        {
            if (!DatabaseQuench.Mentions(text, c.Table)) continue;
            if (!DatabaseQuench.Mentions(text, c.Column) && !(identity is { Kind: ModuleKind.View } && AllColumns.IsMatch(text))) continue;
            if (identity is { Kind: ModuleKind.Function } && DatabaseQuench.Mentions(c.Expression, identity.Name)) continue;
            column = $"{c.Table}.{c.Column}";
            return true;
        }
        return false;
    }
}
