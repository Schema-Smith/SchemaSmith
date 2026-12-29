// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Tool = global::DataTongs.DataTongs;

namespace DataTongs.UnitTests;

[TestFixture]
public class SelectedColumnsMySqlTests
{
    private static readonly string[] Columns = ["id", "Order Date", "Order", "Ship To Name", "note as text"];

    [TestCase("id, Order Date", "id", "Order Date")]
    [TestCase("order date", "Order Date")]
    [TestCase("Ship To Name,note as text", "Ship To Name", "note as text")]
    [TestCase("`Order Date`", "Order Date")]
    [TestCase("`id` AS `id`, Order order", "id", "Order")]
    public void AnEntryThatIsAColumnsName_IsThatColumn(string entries, params string[] expected) =>
        Assert.That(Tool.SelectedColumnsMySql(entries, Columns, "orders"), Is.EquivalentTo(expected).IgnoreCase);

    [TestCase("id AS number")]
    [TestCase("Order Total")]
    [TestCase("missing")]
    [TestCase("UPPER(id)")]
    public void AnyOtherEntry_IsRefusedByName(string entry) =>
        Assert.That(() => Tool.SelectedColumnsMySql($"id, {entry}", Columns, "orders"),
            Throws.InvalidOperationException.With.Message.Contains($"'{entry}'"));
}
