// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Schema.Domain;

namespace Schema.Utility;

/// <summary>
/// The spelling SchemaQuench compares a declared column type in, so a tool can tell whether two spellings are the same
/// type without a server: on PostgreSQL <c>numeric(18,0)</c>, <c>decimal(18, 0)</c> and <c>NUMERIC(18)</c> all read
/// <c>NUMERIC(18)</c>, and <c>int[3]</c>, <c>_int4</c> and <c>integer[]</c> all read <c>INT4[]</c>; on MySQL and MariaDB
/// <c>INTEGER</c>, <c>INT4</c> and <c>int(11)</c> read <c>INT</c>, and <c>DEC(18)</c> reads <c>DECIMAL(18,0)</c>. Two
/// declarations of one type return the same string, and so does the type extraction writes for a column declared
/// either way. Rules ported from the deploy's own parse (PostgreSQL <c>ParseTableJsonIntoTempTables</c>, MySQL
/// <c>SchemaSmith_ParseTableJson</c>) and its comparison; an integration test holds them to what the engine reports.
/// </summary>
/// <remarks>
/// It reads the spelling only. What needs the server stays with the deploy: a PostgreSQL type found through the
/// search path, an extension's modifier (PostGIS's <c>geometry(point,4326)</c>), and the MySQL <c>BINARY</c>
/// attribute on a character type, which becomes a collation in the column's character set. SQL Server's comparison
/// takes the declared spelling as written, so it is returned trimmed.
/// </remarks>
public static partial class DeclaredTypeSpelling
{
    /// <param name="platform">The package's platform. <see cref="Platform.MariaDb"/> is told apart from MySQL.</param>
    /// <param name="declaredType">The type as a table file declares it, or as extraction wrote it.</param>
    /// <param name="serverVersionNum">
    /// MySQL only: the server as <c>SchemaSmith_ServerVersionNum</c> numbers it (800 for 8.0). MySQL 8.0 and later report
    /// <c>GEOMETRYCOLLECTION</c> as <c>GEOMCOLLECTION</c>; 0 means a current server.
    /// </param>
    /// <param name="realAsFloat">MySQL and MariaDB: the server's sql_mode has <c>REAL_AS_FLOAT</c>, so <c>REAL</c> is FLOAT.</param>
    public static string Canonical(Platform platform, string declaredType, int serverVersionNum = 0, bool realAsFloat = false)
    {
        if (string.IsNullOrWhiteSpace(declaredType)) return declaredType;
        return platform.GetBasePlatform() switch
        {
            Platform.PostgreSQL => PostgreSql(declaredType.Trim()),
            Platform.MySQL => MySql(declaredType.Trim(), platform == Platform.MariaDb, serverVersionNum, realAsFloat),
            _ => declaredType.Trim()
        };
    }

    // ---- PostgreSQL --------------------------------------------------------------------------------------------

    private static string PostgreSql(string t)
    {
        // The catalog's array spelling, _element, first, so the rest sees an element name.
        if (t.StartsWith('_')) t = t[1..] + "[]";
        // Dimensions and bounds mean nothing to PostgreSQL: int[3] and int[][] are integer[].
        if (ArrayBound().IsMatch(t) || ArrayPair().IsMatch(t)) t = ArrayTail().Replace(t, "[]");
        if (DecimalLead().IsMatch(t)) t = DecimalWord().Replace(t, "NUMERIC", 1);
        t = NumericScaleZero().Replace(t, "NUMERIC($1)");
        t = NumericArrayNoScale().Replace(t, "NUMERIC($1,0)[]");
        if (BareChar().IsMatch(t)) t = "CHAR(1)";
        var flt = FloatPrecision().Match(t);
        // A precision too large to read is left as written, for the engine to refuse.
        if (flt.Success && int.TryParse(flt.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var precision))
            t = precision <= 24 ? "FLOAT4" : "FLOAT8";
        t = PostgreSqlSynonym(t);
        // A serial column is compared as the integer it is; the keyword only tells CREATE to make and own the sequence.
        t = t.Trim().ToUpperInvariant() switch { "SERIAL2" => "INT2", "SERIAL4" => "INT4", "SERIAL8" => "INT8", _ => t };
        // A family's default, written out, is the bare type: 6 for the datetime precision, 1 for BIT's length. Not BIT VARYING,
        // whose bare form is unlimited.
        if (DatetimeDefaultPrecision().IsMatch(t)) t = SixInParens().Replace(t, "", 1);
        if (BitDefaultLength().IsMatch(t)) t = OneInParens().Replace(t, "", 1);
        return CompareForm(t);
    }

    private static string PostgreSqlSynonym(string t)
    {
        switch (t.Trim().ToUpperInvariant())
        {
            case "BIGINT": return "INT8";
            case "BIGINT[]": return "INT8[]";
            case "BOOLEAN[]": return "BOOL[]";
            case "DOUBLE PRECISION[]": return "FLOAT8[]";
            case "FLOAT[]": return "FLOAT8[]";
            case "INTEGER[]": return "INT4[]";
            case "INT[]": return "INT4[]";
            case "REAL[]": return "FLOAT4[]";
            case "SMALLINT[]": return "INT2[]";
            case "BIGSERIAL": return "SERIAL8";
            case "BOOLEAN": return "BOOL";
            case "DOUBLE PRECISION": return "FLOAT8";
            case "FLOAT": return "FLOAT8";
            case "INTEGER": return "INT4";
            case "INT": return "INT4";
            case "REAL": return "FLOAT4";
            case "SMALLINT": return "INT2";
            case "SMALLSERIAL": return "SERIAL2";
            case "SERIAL": return "SERIAL4";
        }
        foreach (var (prefix, word) in new[] { ("bit varying", "VARBIT"), ("character varying", "VARCHAR"), ("character", "CHAR"), ("decimal", "NUMERIC"), ("bpchar", "CHAR") })
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return word + t[prefix.Length..];
        foreach (var (pattern, word) in new[] { (TimestampWithZone(), "TIMESTAMPTZ"), (TimestampWithoutZone(), "TIMESTAMP"), (TimeWithZone(), "TIMETZ"), (TimeWithoutZone(), "TIME") })
            if (pattern.IsMatch(t))
                return word + Precision().Match(t).Value + (t.Contains("[]", StringComparison.Ordinal) ? "[]" : "");
        return t;
    }

    // ---- MySQL and MariaDB -------------------------------------------------------------------------------------

    private static string MySql(string t, bool mariaDb, int serverVersionNum, bool realAsFloat)
    {
        t = MySqlFirstSynonyms(t);
        t = MySqlMoreSynonyms(t, mariaDb, serverVersionNum, realAsFloat);
        if (IsEnumOrSet(t)) t = TrimEnumMembers(t);
        t = BareLengthDefault(t);
        if (DecimalNoScale().IsMatch(t.ToUpperInvariant()))
        {
            var close = t.IndexOf(')');
            t = t[..close] + ",0" + t[close..];
        }
        // A fractional-second precision of 0 is the bare type: DATETIME(0) is stored as datetime.
        if (ZeroFractionalPrecision().IsMatch(t.ToUpperInvariant()))
            t = (t[..t.IndexOf('(')].Trim() + t[(t.IndexOf(')') + 1)..]).Trim();
        if (mariaDb && t.Equals("JSON", StringComparison.OrdinalIgnoreCase)) t = "LONGTEXT";
        if (!mariaDb && t.Equals("VECTOR", StringComparison.OrdinalIgnoreCase)) t = "VECTOR(2048)";
        return IsEnumOrSet(t) ? UpperKeywordOnly(t) : StripIntDisplayWidth(CompareForm(t));
    }

    private static string MySqlFirstSynonyms(string t)
    {
        var u = t.ToUpperInvariant();
        if (u == "INTEGER") return "INT";
        if (u is "BOOL" or "BOOLEAN") return "TINYINT(1)";
        foreach (var (prefix, word) in new[] { ("CHARACTER VARYING", "VARCHAR"), ("CHARACTER", "CHAR"), ("NUMERIC", "DECIMAL"), ("FIXED", "DECIMAL") })
            if (u.StartsWith(prefix, StringComparison.Ordinal)) return word + t[prefix.Length..];
        if (u.StartsWith("DEC(", StringComparison.Ordinal) || u.StartsWith("DEC ", StringComparison.Ordinal) || u == "DEC") return "DECIMAL" + t[3..];
        return t;
    }

    private static string MySqlMoreSynonyms(string t, bool mariaDb, int serverVersionNum, bool realAsFloat)
    {
        var u = t.ToUpperInvariant();
        foreach (var (prefix, word) in new[]
                 {
                     ("DOUBLE PRECISION", "DOUBLE"), ("LONG VARBINARY", "MEDIUMBLOB"), ("LONG VARCHAR", "MEDIUMTEXT"),
                     ("NATIONAL CHARACTER VARYING", "VARCHAR"), ("NATIONAL CHAR VARYING", "VARCHAR"), ("NATIONAL VARCHAR", "VARCHAR"),
                     ("NATIONAL CHARACTER", "CHAR"), ("NATIONAL CHAR", "CHAR"), ("NCHAR VARCHAR", "VARCHAR"), ("NCHAR VARYING", "VARCHAR")
                 })
            if (u.StartsWith(prefix, StringComparison.Ordinal)) return word + t[prefix.Length..];

        var keyword = t.Split('(')[0].Split(' ')[0];
        var rest = t[keyword.Length..];
        var geomCollection = !mariaDb && (serverVersionNum == 0 || serverVersionNum >= 800);
        return keyword.ToUpperInvariant() switch
        {
            "REAL" => (realAsFloat ? "FLOAT" : "DOUBLE") + rest,
            "FLOAT4" => "FLOAT" + rest,
            "FLOAT8" => "DOUBLE" + rest,
            "INT1" => "TINYINT" + rest,
            "INT2" => "SMALLINT" + rest,
            "INT3" or "MIDDLEINT" => "MEDIUMINT" + rest,
            "INT4" => "INT" + rest,
            "INT8" => "BIGINT" + rest,
            "LONG" => "MEDIUMTEXT" + rest,
            "NVARCHAR" => "VARCHAR" + rest,
            "NCHAR" => "CHAR" + rest,
            "GEOMETRYCOLLECTION" => geomCollection ? "GEOMCOLLECTION" + rest : t,
            "GEOMCOLLECTION" => geomCollection ? t : "GEOMETRYCOLLECTION" + rest,
            _ => t
        };
    }

    // A bare length-taking type takes its default length; whatever follows the keyword is kept after it.
    private static string BareLengthDefault(string t)
    {
        var keyword = t.Split(' ')[0];
        var rest = t[keyword.Length..];
        if (rest.TrimStart().StartsWith('(')) return t;
        return keyword.ToUpperInvariant() switch
        {
            "DECIMAL" => "DECIMAL(10,0)" + rest,
            "CHAR" => "CHAR(1)" + rest,
            "BIT" => "BIT(1)" + rest,
            "BINARY" => "BINARY(1)" + rest,
            _ => t
        };
    }

    private static bool IsEnumOrSet(string t)
    {
        var u = t.TrimStart().ToUpperInvariant();
        return u.StartsWith("ENUM", StringComparison.Ordinal) || u.StartsWith("SET", StringComparison.Ordinal);
    }

    // A member loses its trailing spaces when the column is created.
    private static string TrimEnumMembers(string t)
    {
        var output = new StringBuilder();
        var member = new StringBuilder();
        var inQuote = false;
        for (var i = 0; i < t.Length; i++)
        {
            var ch = t[i];
            if (!inQuote)
            {
                output.Append(ch);
                if (ch == '\'') { inQuote = true; member.Clear(); }
            }
            else if (ch == '\\' && i + 1 < t.Length) { member.Append(ch).Append(t[++i]); }
            else if (ch == '\'' && i + 1 < t.Length && t[i + 1] == '\'') { member.Append("''"); i++; }
            else if (ch == '\'') { output.Append(member.ToString().TrimEnd(' ')).Append('\''); inQuote = false; }
            else member.Append(ch);
        }
        return output.ToString();
    }

    // The member list is data, so only the keyword is upper-cased.
    private static string UpperKeywordOnly(string t)
    {
        var paren = t.IndexOf('(');
        return paren < 0 ? t.ToUpperInvariant() : t[..paren].ToUpperInvariant() + t[paren..];
    }

    // INT(11) and YEAR(4) carry a display width MySQL 8.0.19 stopped reporting and MariaDB still reports.
    private static string StripIntDisplayWidth(string t)
    {
        t = t.Replace(" /* MARIADB-5.3 */", "", StringComparison.OrdinalIgnoreCase).Trim();
        var paren = t.IndexOf('(');
        if (paren < 0) return t;
        if (!new[] { "TINYINT", "SMALLINT", "MEDIUMINT", "INT", "INTEGER", "BIGINT", "YEAR" }.Contains(t[..paren].Trim())) return t;
        var close = t.IndexOf(')', paren);
        if (close < 0 || !t[(paren + 1)..close].All(char.IsAsciiDigit) || close == paren + 1) return t;
        return t[..paren] + t[(close + 1)..];
    }

    // ---- Both ---------------------------------------------------------------------------------------------------

    // The comparison's own normalisation: upper case, no space beside a parenthesis or a comma.
    private static string CompareForm(string t) =>
        t.ToUpperInvariant().Replace(" (", "(").Replace("( ", "(").Replace(" )", ")").Replace(", ", ",").Replace(" ,", ",").Trim();

    [GeneratedRegex(@"\[\s*[0-9]+\s*\]\s*$")] private static partial Regex ArrayBound();
    [GeneratedRegex(@"\]\s*\[")] private static partial Regex ArrayPair();
    [GeneratedRegex(@"(\s*\[\s*[0-9]*\s*\])+\s*$")] private static partial Regex ArrayTail();
    [GeneratedRegex(@"^\s*dec(imal)?\s*(\(|\[|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex DecimalLead();
    [GeneratedRegex(@"^\s*dec(imal)?\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex DecimalWord();
    [GeneratedRegex(@"^\s*NUMERIC\s*\(\s*([0-9]+)\s*,\s*0\s*\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex NumericScaleZero();
    [GeneratedRegex(@"^\s*NUMERIC\s*\(\s*([0-9]+)\s*\)\s*\[\]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex NumericArrayNoScale();
    [GeneratedRegex(@"^\s*(char|character)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex BareChar();
    [GeneratedRegex(@"^\s*float\s*\(\s*([0-9]+)\s*\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex FloatPrecision();
    [GeneratedRegex(@"^\s*timestamp\s*(\([0-9]+\))?\s*with\s+time\s+zone\s*(\[\])?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex TimestampWithZone();
    [GeneratedRegex(@"^\s*timestamp\s*(\([0-9]+\))?\s*without\s+time\s+zone\s*(\[\])?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex TimestampWithoutZone();
    [GeneratedRegex(@"^\s*time\s*(\([0-9]+\))?\s*with\s+time\s+zone\s*(\[\])?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex TimeWithZone();
    [GeneratedRegex(@"^\s*time\s*(\([0-9]+\))?\s*without\s+time\s+zone\s*(\[\])?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex TimeWithoutZone();
    [GeneratedRegex(@"\([0-9]+\)")] private static partial Regex Precision();
    [GeneratedRegex(@"^(TIMESTAMPTZ|TIMESTAMP|TIMETZ|TIME)\(6\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex DatetimeDefaultPrecision();
    [GeneratedRegex(@"\(6\)")] private static partial Regex SixInParens();
    [GeneratedRegex(@"^BIT\(1\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex BitDefaultLength();
    [GeneratedRegex(@"\(1\)")] private static partial Regex OneInParens();
    [GeneratedRegex(@"^DECIMAL *\( *[0-9]+ *\)")] private static partial Regex DecimalNoScale();
    [GeneratedRegex(@"^(DATETIME|TIMESTAMP|TIME) *\( *0 *\)")] private static partial Regex ZeroFractionalPrecision();
}
