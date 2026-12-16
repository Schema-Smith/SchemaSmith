// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// <see cref="DeclaredTypeSpelling"/> held to MySQL and MariaDB: a real column of each declared spelling, read back from
/// <c>COLUMN_TYPE</c>, which is what extraction writes. The C# spelling of the declaration must be the C# spelling of
/// what the server reports.
/// </summary>
public abstract class DeclaredTypeSpellingSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainDb { get; }
    protected abstract string MainConnectionString { get; }

    private static readonly string[] Declared =
    [
        "INTEGER", "INT", "INT4", "int(11)", "INT UNSIGNED", "INT4 UNSIGNED", "BIGINT", "INT8", "SMALLINT", "INT2", "TINYINT", "INT1",
        "MEDIUMINT", "INT3", "MIDDLEINT", "BOOL", "BOOLEAN", "TINYINT(1)",
        "DECIMAL", "DECIMAL(10)", "DECIMAL(10,0)", "NUMERIC(10,2)", "DEC(10, 2)", "FIXED(10,2)", "NUMERIC(18)",
        "REAL", "DOUBLE", "DOUBLE PRECISION", "FLOAT", "FLOAT4", "FLOAT8",
        "CHAR", "CHAR(1)", "CHARACTER(5)", "VARCHAR(10)", "CHARACTER VARYING(10)", "LONG VARCHAR", "MEDIUMTEXT", "LONG VARBINARY", "MEDIUMBLOB",
        "BIT", "BIT(1)", "BINARY", "BINARY(1)", "YEAR", "enum('web ','Store')", "enum('web','Store')", "DATE", "DATETIME(3)", "JSON",
        "DATETIME", "DATETIME(0)", "TIME(0)", "TIMESTAMP(0)", "TIME(6)"
    ];

    [Test]
    public void EachSpelling_ReadsAsTheServerReportsIt()
    {
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT SchemaSmith_ServerVersionNum(), @@SESSION.sql_mode LIKE '%REAL_AS_FLOAT%'";
        int version; bool realAsFloat;
        using (var reader = cmd.ExecuteReader()) { reader.Read(); version = Convert.ToInt32(reader.GetValue(0)); realAsFloat = Convert.ToInt32(reader.GetValue(1)) == 1; }
        string Canonical(string type) => DeclaredTypeSpelling.Canonical(Platform, type, version, realAsFloat);

        var table = $"zz_typespelling_{Guid.NewGuid():N}"[..28];
        try
        {
            cmd.CommandText = $"CREATE TABLE `{MainDb}`.`{table}` ({string.Join(", ", Declared.Select((d, i) => $"c{i} {d}"))})";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"SELECT COLUMN_NAME, COLUMN_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}'";
            var reported = new Dictionary<int, string>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                    reported[int.Parse(reader.GetString(0)[1..])] = reader.GetString(1);
            Assert.That(reported, Has.Count.EqualTo(Declared.Length), "setup: a column for every spelling");

            var mismatches = Enumerable.Range(0, Declared.Length)
                .Where(i => Canonical(Declared[i]) != Canonical(reported[i]))
                .Select(i => $"{Declared[i]} reads {Canonical(Declared[i])}, the server reports {reported[i]} ({Canonical(reported[i])})").ToList();
            Assert.That(mismatches, Is.Empty, "each declaration reads as what the server reports for it");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{MainDb}`.`{table}`";
            cmd.ExecuteNonQuery();
        }
    }
}
