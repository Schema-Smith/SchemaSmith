// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Domain;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>What a table asks of its rows when only the package has it: a preview answers for a table the run would create as the deploy will.</summary>
internal static partial class DeclaredRowNeeds
{
    [GeneratedRegex(@"^\s*(\[?(row_?version|timestamp)\]?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RowVersionType();

    [GeneratedRegex(@"\bIDENTITY\b|\b(SMALL|BIG)?SERIAL\d?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Numbered();

    /// <param name="platform">The target's platform.</param>
    /// <param name="table">The table as its file declares it.</param>
    /// <param name="matchColumns">The match columns the delivery names, or null for the table's primary key.</param>
    /// <param name="dataColumns">The columns the data has, or null when that is not known.</param>
    /// <returns>Null when the package does not say what a row is matched by, or whether that can be NULL.</returns>
    internal static RowNeeds Of(Platform platform, Table table, string matchColumns, IReadOnlyCollection<string> dataColumns)
    {
        var primary = table.Indexes.Where(i => i.PrimaryKey).ToList();
        if (primary.Exists(Conditional) || primary.Count > 1) return null;
        var key = primary.SelectMany(i => KeyColumns(platform, i)).ToList();
        var match = string.IsNullOrWhiteSpace(matchColumns) ? key : RowNeeds.Columns(matchColumns, platform);
        if (match.Count == 0) return null;
        // Without its key in the data, a MySQL delivery finds rows by another unique index the data has whole.
        if (platform.GetBasePlatform() == Platform.MySQL && dataColumns != null && match.Exists(m => !Has(dataColumns, m)))
            match.AddRange(table.Indexes.Where(i => (i.Unique || i.UniqueConstraint) && !i.PrimaryKey && !Conditional(i)).Select(i => KeyColumns(platform, i))
                .FirstOrDefault(columns => columns.Count > 0 && columns.TrueForAll(c => Has(dataColumns, c))) ?? []);

        var columns = table.Columns.ToLookup(c => Stored(platform, c.Name), StringComparer.OrdinalIgnoreCase);
        if (match.Exists(m => columns[m].Count() != 1 || Conditional(columns[m].Single()))) return null;
        var written = table.Columns.Where(c => !Conditional(c) && !ServerWrites(c)).ToList();
        return new RowNeeds(Names(written.Where(c => !c.Nullable || Has(key, Stored(platform, c.Name)))), Names(written.Where(ServerFills)), match);

        HashSet<string> Names(IEnumerable<Column> of) => of.Select(c => Stored(platform, c.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool Has(IEnumerable<string> names, string name) => names.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static bool Conditional(Column column) => !string.IsNullOrWhiteSpace(column.ShouldApplyExpression);

    private static bool Conditional(Domain.Index index) => !string.IsNullOrWhiteSpace(index.ShouldApplyExpression);

    private static List<string> KeyColumns(Platform platform, Domain.Index index) =>
        [.. Identifier.SplitDelimitedList(index.IndexColumns ?? "", platform).Select(c => Stored(platform, WithoutOrder(c.Trim())))];

    private static string WithoutOrder(string column) =>
        column.EndsWith(" DESC", StringComparison.OrdinalIgnoreCase) ? column[..^5].TrimEnd() : column.EndsWith(" ASC", StringComparison.OrdinalIgnoreCase) ? column[..^4].TrimEnd() : column;

    private static string Stored(Platform platform, string name)
    {
        var bare = Identifier.Unwrap((name ?? "").Trim(), platform);
        return platform.GetBasePlatform() == Platform.PostgreSQL ? PostgreSqlStoredNames.OfIdentifier(bare) : bare;
    }

    private static bool ServerWrites(Column column) => column switch
    {
        SqlServerColumn c => !string.IsNullOrWhiteSpace(c.ComputedExpression) || !string.IsNullOrWhiteSpace(c.GeneratedAlways) || c.Hidden || RowVersionType().IsMatch(c.DataType ?? ""),
        PostgreSqlColumn c => !string.IsNullOrWhiteSpace(c.GenerationExpression),
        MySqlColumn c => !string.IsNullOrWhiteSpace(c.GenerationExpression),
        _ => false
    };

    private static bool ServerFills(Column column) => !string.IsNullOrWhiteSpace(column.Default) || Numbered().IsMatch(column.DataType ?? "")
        || column is MySqlColumn { AutoIncrement: true } || (column is PostgreSqlColumn { Generated: { } generated } && Numbered().IsMatch(generated));
}
