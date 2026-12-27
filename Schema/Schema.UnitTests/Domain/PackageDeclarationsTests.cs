// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Schema.Domain;
using Schema.Domain.MariaDb;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;

namespace Schema.UnitTests.Domain;

[TestFixture]
public class PackageDeclarationsTests
{
    // Lists of the domain model whose items are not objects of their own: data rows, parts of a clause, a script folder.
    private static readonly string[] NotObjects =
        ["Table.DataDelivery", "Template.ComponentLoadErrors", "Template.FileTokenErrors", "Template.DeprecationNotices", "Template.LoadNotices", "Template.SpellingNotices"];

    private static IEnumerable<(string Path, Type Item)> NamedLists(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(List<>))
            .Select(p => (Path: $"{p.DeclaringType!.Name}.{p.Name}", Item: p.PropertyType.GetGenericArguments()[0]))
            .Where(l => l.Item.IsClass && l.Item != typeof(string) && l.Item != typeof(TemplateFolder) && l.Item != typeof(SqlScript) && !NotObjects.Contains(l.Path));

    /// <summary>A new list in the domain model is a new kind of object: it has to be one of the kinds, or be named above.</summary>
    [TestCase(Platform.SqlServer, typeof(SqlServerTable), new[] { typeof(SqlServerIndexedView) }, new[] { "IndexedViews", "SqlServerSequences" })]
    [TestCase(Platform.PostgreSQL, typeof(PostgreSqlTable), new[] { typeof(PostgreSqlMaterializedView), typeof(PostgreSqlDomainType) }, new[] { "MaterializedViews", "DomainTypes", "EnumTypes", "Sequences" })]
    [TestCase(Platform.MySQL, typeof(MySqlTable), new Type[0], new[] { "Events" })]
    [TestCase(Platform.MariaDb, typeof(MariaDbTable), new Type[0], new[] { "Events", "MariaDbSequences" })]
    public void EveryListOfObjectsTheDomainModelHolds_IsOneOfTheKinds(Platform platform, Type table, Type[] owners, string[] templateLists)
    {
        var lists = NamedLists(table).Concat(owners.SelectMany(NamedLists)).Select(l => l.Path).ToList();
        // "table" is Template.Tables; the rest of the template's lists belong to one engine each, checked below.
        Assert.That(PackageDeclarations.Kinds(platform), Has.Count.EqualTo(1 + lists.Count + templateLists.Length),
            $"kinds: {string.Join(", ", PackageDeclarations.Kinds(platform))}; lists: {string.Join(", ", lists.Concat(templateLists))}");
    }

    [Test]
    public void EveryListOfObjectsTheTemplateHolds_BelongsToAnEngine() =>
        Assert.That(NamedLists(typeof(Template)).Select(l => l.Path["Template.".Length..]), Is.EquivalentTo(new[]
        {
            "Tables", "IndexedViews", "SqlServerSequences", "MaterializedViews", "DomainTypes", "EnumTypes", "Sequences", "Events", "MariaDbSequences"
        }), "a new list of the template is a new kind of object: add it to PackageDeclarations and to the engines above");

    [Test]
    public void APartOfATable_CarriesItsTablesGateAndItsOwn_AndItsNameUnquoted()
    {
        var template = new Template { Name = "Main" };
        template.Tables.Add(new MySqlTable
        {
            Name = "`Orders`", ShouldApplyExpression = "1 = 1",
            Indexes = [new() { Name = "`ix``a`", ShouldApplyExpression = "2 = 2" }, new() { Name = "ix_b" }]
        });

        var indexes = PackageDeclarations.InTables(template).Where(d => d.Kind == PackageDeclarations.Index).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(indexes.Select(i => i.Name), Is.EqualTo(new[] { "ix`a", "ix_b" }));
            Assert.That(indexes[0].Gates, Is.EqualTo(new[] { "1 = 1", "2 = 2" }));
            Assert.That(indexes[1].Gates, Is.EqualTo(new[] { "1 = 1" }));
            Assert.That(indexes[0].OwnerLabel, Is.EqualTo("table Orders"));
        });
    }
}
