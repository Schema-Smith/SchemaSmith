// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
using System;
using System.Collections.Generic;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// Which statements a delivery sends to which MySQL or MariaDB. The unit tests hold each line to it by its version, and the integration
/// tests hold the server they run on.
/// </summary>
internal static class MySqlDeliveryLines
{
    /// <param name="InParts">The file is read value by value, in parts, because the server has no JSON_TABLE it can use.</param>
    /// <param name="HiddenIndex">The catalog column that tells of an index the server does not use; null where it has none.</param>
    /// <param name="JoinWords">The words that keep MariaDB's join cache out of a part. MySQL refuses them.</param>
    /// <param name="Refused">No data is delivered to this server.</param>
    internal sealed record Line(bool MariaDb, int From, string Version, bool InParts, string HiddenIndex, bool JoinWords, bool Refused = false)
    {
        public int Comparable => From / 10000 * 100 + From / 100 % 100;
        public override string ToString() => Version;
    }

    internal static readonly IReadOnlyList<Line> All =
    [
        new(false,  50700, "5.7.44",                 InParts: false, HiddenIndex: null,         JoinWords: false, Refused: true),
        new(false,  80011, "8.0.11",                 InParts: true,  HiddenIndex: "IS_VISIBLE", JoinWords: false),
        new(false,  80013, "8.0.15",                 InParts: false, HiddenIndex: "IS_VISIBLE", JoinWords: false),
        new(false,  80016, "8.0.16",                 InParts: true,  HiddenIndex: "IS_VISIBLE", JoinWords: false),
        new(false,  80017, "8.0.22",                 InParts: false, HiddenIndex: "IS_VISIBLE", JoinWords: false),
        new(false,  80400, "8.4.13",                 InParts: false, HiddenIndex: "IS_VISIBLE", JoinWords: false),
        new(false,  90000, "9.7.0",                  InParts: false, HiddenIndex: "IS_VISIBLE", JoinWords: false),
        new(true,  100200, "10.2.44-MariaDB",        InParts: true,  HiddenIndex: null,         JoinWords: true),
        new(true,  100600, "10.6.19-MariaDB",        InParts: true,  HiddenIndex: "IGNORED",    JoinWords: true),
        new(true,  100620, "10.6.28-MariaDB",        InParts: false, HiddenIndex: "IGNORED",    JoinWords: false),
        new(true,  110400, "11.4.3-MariaDB",         InParts: true,  HiddenIndex: "IGNORED",    JoinWords: true),
        new(true,  110404, "11.4.4-MariaDB",         InParts: false, HiddenIndex: "IGNORED",    JoinWords: false),
        new(true,  110800, "11.8.3-MariaDB",         InParts: false, HiddenIndex: "IGNORED",    JoinWords: false),
        new(true,  120300, "12.3.1-MariaDB",         InParts: false, HiddenIndex: "IGNORED",    JoinWords: false),
    ];

    /// <summary>What a delivery to a table without an index on its key sends, and asks the catalog, on this line.</summary>
    public static void Hold(Line line, string script, string indexQuery)
    {
        Assert.Multiple(() =>
        {
            Assert.That(script.Contains("chunks of up to", StringComparison.Ordinal), Is.EqualTo(line.InParts), $"{line}: in parts");
            Assert.That(script.Contains("JSON_TABLE(", StringComparison.Ordinal), Is.EqualTo(!line.InParts), $"{line}: with JSON_TABLE");
            Assert.That(script.Contains("SET STATEMENT", StringComparison.Ordinal), Is.EqualTo(line.JoinWords), $"{line}: MariaDB's own words");
            Assert.That(script, Does.Not.Contain("FORCE INDEX"), $"{line}: no index to name");
            foreach (var column in new[] { "IS_VISIBLE", "IGNORED" })
                Assert.That(indexQuery.Contains(column, StringComparison.Ordinal), Is.EqualTo(column == line.HiddenIndex), $"{line}: asks {column}");
        });
    }
}
