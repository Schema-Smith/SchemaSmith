// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Globalization;

namespace Schema.Utility;

/// <summary>Whether the SQL Server database a command is connected to tells two names apart by case alone: its collation decides.</summary>
public static class SqlServerNameCase
{
    // ComparisonStyle is a bit mask whose first bit is "ignore case"; a binary collation has none.
    private const string Sql =
        "SELECT CASE WHEN CAST(COLLATIONPROPERTY(CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS NVARCHAR(128)), 'ComparisonStyle') AS INT) & 1 = 0 THEN 1 ELSE 0 END";

    public static bool KeptApart(IDbCommand command)
    {
        command.CommandText = Sql;
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }
}
