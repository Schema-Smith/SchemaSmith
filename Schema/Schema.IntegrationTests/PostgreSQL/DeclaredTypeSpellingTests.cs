// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.PostgreSQL;

/// <summary>
/// <see cref="DeclaredTypeSpelling"/> held to the engine: a real column of each declared spelling, read back as extraction
/// writes it (<c>ColumnDataType</c>) and as the server resolves it (<c>format_type</c>). The C# spelling of the declaration
/// must be the C# spelling of what extraction wrote, and two declarations must read the same exactly when the server
/// made them the same type.
/// </summary>
[Category("PostgreSQL")]
[TestFixture]
[Category("Integration")]
public class DeclaredTypeSpellingTests
{
    private static readonly string[] Declared =
    [
        "int", "integer", "int4", "int[3]", "int[][]", "_int4", "integer[]", "bigint", "int8", "smallint", "int2",
        "real", "float4", "float", "float8", "float(10)", "float(30)", "double precision",
        "numeric", "numeric(18,0)", "decimal(18,0)", "decimal(18, 0)", "dec(10,2)", "numeric(18)", "numeric(18,2)", "numeric(18)[]", "numeric(18,0)[]",
        "char", "character", "character(5)", "char(5)", "bpchar(5)", "varchar(10)", "character varying(10)", "varchar", "text", "_text", "text[]",
        "bit(3)", "bit varying(5)", "varbit(5)", "boolean", "bool",
        "timestamp", "timestamp(3)", "timestamp without time zone", "timestamp(3) without time zone", "timestamptz", "timestamp with time zone",
        "timestamp(3) with time zone", "time with time zone", "timetz", "time(2)", "timestamptz[]",
        "interval", "date", "uuid", "jsonb", "json", "bytea", "money", "serial", "bigserial", "smallserial",
        "timestamp(6)", "timestamptz(6)", "time(6)", "timetz(6)", "timestamp(6) with time zone", "time(6)[]",
        "bit", "bit(1)", "bit varying(1)", "float(53)", "float(24)"
    ];

    // The server keeps a datetime precision of 6 written out as one, though it is the family's default; the deploy compares
    // timestamp(6) and timestamp as one type, as extraction writes them, and so does the spelling.
    private static string WithoutFamilyDefault(string formatType) => formatType.Replace("(6)", "");

    [Test]
    public void EachSpelling_ReadsAsWhatExtractionWrote_AndOnlyTheServersOwnTypesReadAlike()
    {
        using var connection = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        var table = $"zz_typespelling_{Guid.NewGuid():N}"[..28];
        try
        {
            cmd.CommandText = $"CREATE TABLE public.\"{table}\" ({string.Join(", ", Declared.Select((d, i) => $"c{i} {d}"))})";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $@"
SELECT c.column_name,
       ""SchemaSmith"".""ColumnDataType""(c.data_type, c.udt_schema, c.udt_name, c.domain_schema, c.domain_name, c.character_maximum_length,
                                       c.numeric_precision, c.numeric_scale, c.datetime_precision, a.atttypid, a.atttypmod),
       FORMAT_TYPE(a.atttypid, a.atttypmod)
  FROM information_schema.columns c
  JOIN pg_attribute a ON a.attrelid = 'public.""{table}""'::regclass AND a.attname = c.column_name
 WHERE c.table_schema = 'public' AND c.table_name = '{table}'";
            var read = new Dictionary<int, (string Extracted, string Server)>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                    read[int.Parse(reader.GetString(0)[1..])] = (reader.GetString(1), reader.GetString(2));
            Assert.That(read, Has.Count.EqualTo(Declared.Length), "setup: a column for every spelling");

            var mismatches = Enumerable.Range(0, Declared.Length)
                .Where(i => DeclaredTypeSpelling.Canonical(Platform.PostgreSQL, Declared[i]) != DeclaredTypeSpelling.Canonical(Platform.PostgreSQL, read[i].Extracted))
                .Select(i => $"{Declared[i]} reads {DeclaredTypeSpelling.Canonical(Platform.PostgreSQL, Declared[i])}, extraction wrote {read[i].Extracted} " +
                             $"({DeclaredTypeSpelling.Canonical(Platform.PostgreSQL, read[i].Extracted)})").ToList();
            var wrongGroups = (from i in Enumerable.Range(0, Declared.Length)
                               from j in Enumerable.Range(i + 1, Declared.Length - i - 1)
                               let sameHere = DeclaredTypeSpelling.Canonical(Platform.PostgreSQL, Declared[i]) == DeclaredTypeSpelling.Canonical(Platform.PostgreSQL, Declared[j])
                               let sameOnServer = WithoutFamilyDefault(read[i].Server) == WithoutFamilyDefault(read[j].Server)
                               where sameHere != sameOnServer
                               select $"{Declared[i]} / {Declared[j]}: {(sameHere ? "read alike" : "read differently")}, server says {read[i].Server} / {read[j].Server}").ToList();
            Assert.Multiple(() =>
            {
                Assert.That(mismatches, Is.Empty, "each declaration reads as what extraction wrote for it");
                Assert.That(wrongGroups, Is.Empty, "two spellings read alike exactly when the server made them one type");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS public.\"{table}\"";
            cmd.ExecuteNonQuery();
        }
    }
}
