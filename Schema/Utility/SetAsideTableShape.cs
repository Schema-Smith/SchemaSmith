// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using log4net;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.Utility;

/// <summary>
/// The table of foreign keys a rebuild set aside once held each key's definition as text, which the restore ran. It now
/// holds the key's parts. A table still in the old shape is dropped before the kindle creates the new one, and every row
/// it held is named in the log with its recorded definition, for a person to review: none of it is run.
/// </summary>
public static class SetAsideTableShape
{
    private static ILog Log => LogFactory.GetLogger("ProgressLog");

    internal static (string HasOldShape, string ReadRows, string Drop) Sql(Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => (
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'SchemaSmith.RebuildSetAsideForeignKeys') AND name = N'Definition'",
            "SELECT [ChildSchema], [ChildTable], [KeyName], [Definition] FROM SchemaSmith.RebuildSetAsideForeignKeys",
            "DROP TABLE SchemaSmith.RebuildSetAsideForeignKeys"),
        Platform.PostgreSQL => (
            "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'SchemaSmith' AND table_name = 'RebuildSetAsideForeignKeys' AND column_name = 'Definition'",
            "SELECT \"ChildSchema\", \"ChildTable\", \"KeyName\", \"Definition\" FROM \"SchemaSmith\".\"RebuildSetAsideForeignKeys\"",
            "DROP TABLE \"SchemaSmith\".\"RebuildSetAsideForeignKeys\""),
        _ => (
            "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SchemaSmith_RebuildSetAsideForeignKeys' AND COLUMN_NAME = 'Definition'",
            "SELECT ChildSchema, ChildTable, KeyName, Definition FROM SchemaSmith_RebuildSetAsideForeignKeys",
            "DROP TABLE SchemaSmith_RebuildSetAsideForeignKeys"),
    };

    public static void RetireOldShape(IDbCommand command, Platform platform)
    {
        var sql = Sql(platform);
        command.CommandText = sql.HasOldShape;
        if (!long.TryParse(Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture), out var oldShape) || oldShape == 0) return;

        var rows = new List<string>();
        command.CommandText = sql.ReadRows;
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                rows.Add($"{reader.GetValue(0)}.{reader.GetValue(1)}.{reader.GetValue(2)}: {reader.GetValue(3)}");

        command.CommandText = sql.Drop;
        command.ExecuteNonQuery();
        Log.Info(rows.Count == 0
            ? "  Replaced the table of set-aside foreign keys with its new shape (it was empty)"
            : $"  Replaced the table of set-aside foreign keys with its new shape. It held {rows.Count} key(s) an earlier build set aside "
              + "and had not restored; they are not restored automatically. Review each and add it again by hand if it is still wanted:");
        foreach (var row in rows) Log.Warn($"  Set-aside foreign key not restored: {row}");
    }
}
