// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.UnitTests;

/// <summary>
/// A view is run again after a table it reads has changed. The change audit joins schema, table and column with dots, and a
/// name may hold a dot or a parenthesis itself, so the table's name must be among those read from a row.
/// </summary>
public class ChangedTableNameTests
{
    [TestCase("table", "dbo.Orders", true, "Orders")]
    [TestCase("column", "dbo.Orders.Total", true, "Orders")]
    [TestCase("table", "dbo.[Orders]", true, "Orders")]
    [TestCase("table", "Orders", false, "Orders")]
    [TestCase("column", "Orders.Total", false, "Orders")]
    [TestCase("column", "dbo.Order Details.Unit Price", true, "Order Details")]
    public void AnOrdinaryName_IsReadAlone(string type, string row, bool hasSchema, string table)
    {
        Assert.That(DatabaseQuench.TableNamesIn(type, row, hasSchema), Is.EqualTo(new[] { table }));
    }

    [TestCase("table", "dbo.Orders (old)", true, "Orders (old)")]
    [TestCase("column", "dbo.Orders (old).Total", true, "Orders (old)")]
    [TestCase("column", "Orders (old).Total", false, "Orders (old)")]
    [TestCase("column", "dbo.Orders.Total (EUR)", true, "Orders")]
    [TestCase("table", "a.b.c", true, "b.c")]
    [TestCase("table", "a.b.c", true, "c")]
    [TestCase("column", "a.b.c.Total", true, "b.c")]
    [TestCase("column", "a.b.Net.Total", true, "b")]
    [TestCase("column", "b.c.Total", false, "b.c")]
    public void ANameWithADotOrAParenthesis_IsAmongThoseRead(string type, string row, bool hasSchema, string table)
    {
        Assert.That(DatabaseQuench.TableNamesIn(type, row, hasSchema).ToList(), Has.Member(table));
    }
}
