// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using Schema.Domain;

namespace SchemaQuench.UnitTests;

// A script that names a column still to be replaced waits for the final pass; one that does not, or that the replacement
// itself waits for, runs where its slot puts it.
[TestFixture]
public class ColumnsStillToReplaceTests
{
    private static readonly List<(string, string, string)> Columns = [("Orders", "Total", "[dbo].[AddTax]([Net])")];

    [TestCase("CREATE VIEW dbo.a WITH SCHEMABINDING AS SELECT Id, Total FROM dbo.Orders", true)]
    [TestCase("CREATE VIEW dbo.a AS SELECT id, [total] FROM [dbo].[orders]", true)]
    [TestCase("CREATE SECURITY POLICY dbo.p ADD FILTER PREDICATE dbo.f(Total) ON dbo.Orders", true)]
    [TestCase("CREATE VIEW dbo.a AS SELECT * FROM dbo.Orders", true)]
    [TestCase("CREATE VIEW dbo.a AS SELECT o.* FROM dbo.Orders o", true)]
    [TestCase("CREATE VIEW dbo.a AS SELECT Id FROM dbo.Orders", false)]
    [TestCase("CREATE VIEW dbo.a AS SELECT Id * 2 AS Twice FROM dbo.Orders", false)]
    [TestCase("CREATE VIEW dbo.a AS SELECT Total FROM dbo.Invoices", false)]
    [TestCase("CREATE FUNCTION dbo.AddTax(@Total INT) RETURNS INT AS BEGIN /* for Orders */ RETURN @Total END", false)]
    [TestCase("CREATE FUNCTION dbo.AddTax(@n INT) RETURNS INT AS BEGIN /* Total of Orders */ RETURN @n END", false)]
    [TestCase("CREATE FUNCTION dbo.Other(@n INT) RETURNS INT AS BEGIN RETURN (SELECT MAX(Total) FROM dbo.Orders) END", true)]
    public void AScriptWaitsOnlyWhenItReadsTheColumn(string text, bool waits)
    {
        var read = ColumnsStillToReplace.IsReadBy(new SqlScript { Batches = { text } }, Platform.SqlServer, Columns, out var column);

        Assert.Multiple(() =>
        {
            Assert.That(read, Is.EqualTo(waits));
            Assert.That(column, Is.EqualTo(waits ? "Orders.Total" : null));
        });
    }

    [Test]
    public void WithNothingToReplace_NoScriptWaits() =>
        Assert.That(ColumnsStillToReplace.IsReadBy(new SqlScript { Batches = { "SELECT Total FROM Orders" } }, Platform.SqlServer, [], out _), Is.False);
}
