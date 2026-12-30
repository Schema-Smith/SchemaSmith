// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using Schema.Delivery;
using Schema.Domain;
using Schema.Domain.PostgreSQL;

namespace SchemaQuench.UnitTests;

[TestFixture]
public class TablesDeclaredDifferentlyTests
{
    private static PostgreSqlTemplate Template(string name, params PostgreSqlTable[] tables)
    {
        var template = new PostgreSqlTemplate { Name = name };
        template.Tables.AddRange(tables);
        return template;
    }

    private static PostgreSqlTable Orders(Action<PostgreSqlTable> change = null, string schema = "public", string name = "orders")
    {
        var table = new PostgreSqlTable { Schema = schema, Name = name, Columns = [new PostgreSqlColumn { Name = "id", DataType = "int" }] };
        change?.Invoke(table);
        return table;
    }

    private static int Pairs(PostgreSqlTable own, PostgreSqlTable other, string ownSchema = "", string otherSchema = "", string off = null, bool indexOnly = false)
    {
        var second = Template("B", other);
        second.IndexOnlyTableQuenches = indexOnly;
        return TablesDeclaredDifferently.Candidates(Template("A", own), ownSchema, [(second, otherSchema)], Platform.PostgreSQL,
            (template, setting) => off != $"{template.Name}.{setting}").Count;
    }

    // Each template drops what its own file leaves out, so the setting that counts is the one of the template without the part.
    [Test]
    public void APartTheOtherTemplatesSettingKeeps_IsNoCandidate()
    {
        static PostgreSqlTable WithNote() => Orders(t => t.Columns.Add(new PostgreSqlColumn { Name = "note", DataType = "text" }));
        static PostgreSqlTable WithIndex() => Orders(t => t.Indexes.Add(new PostgreSqlIndex { Name = "ix", IndexColumns = "id" }));
        Assert.Multiple(() =>
        {
            Assert.That(Pairs(WithNote(), Orders(), off: "B.DropColumnsRemovedFromProduct"), Is.Zero);
            Assert.That(Pairs(Orders(), WithNote(), off: "A.DropColumnsRemovedFromProduct"), Is.Zero);
            Assert.That(Pairs(WithNote(), Orders(), off: "A.DropColumnsRemovedFromProduct"), Is.EqualTo(1), "B still drops the column");
            Assert.That(Pairs(WithNote(), Orders(), off: "B.DropIndexesRemovedFromProduct"), Is.EqualTo(1), "another part's setting");
            Assert.That(Pairs(WithNote(), Orders(t => t.DropColumnsRemovedFromProduct = false)), Is.Zero, "the table's own setting");
            Assert.That(Pairs(WithNote(), Orders(t => t.Columns[0].DataType = "bigint"), off: "B.DropColumnsRemovedFromProduct"), Is.EqualTo(1), "two types of one column");
            Assert.That(Pairs(WithIndex(), Orders(), off: "B.DropIndexesRemovedFromProduct"), Is.Zero);
            Assert.That(Pairs(Orders(t => t.Policies.Add(new PostgreSqlPolicy { Name = "p" })), Orders()), Is.EqualTo(1), "a policy is dropped");
            Assert.That(Pairs(Orders(t => t.Policies.Add(new PostgreSqlPolicy { Name = "p" })), Orders(), off: "B.PreventDrop"), Is.Zero, "but for PreventDrop");
        });
    }

    [Test]
    public void AnIndexOnlyTemplate_IsComparedByItsIndexesAlone()
    {
        static PostgreSqlTable Indexed(params string[] names) =>
            Orders(t => t.Indexes.AddRange(names.Select(n => new PostgreSqlIndex { Name = n, IndexColumns = "id" })));
        static PostgreSqlTable IndexesAlone(params string[] names) { var t = Indexed(names); t.Columns.Clear(); return t; }
        static PostgreSqlTable WithStatistic() => Orders(t => t.Statistics.Add(new Schema.Domain.PostgreSQL.Statistic { Name = "st" }));
        Assert.Multiple(() =>
        {
            Assert.That(Pairs(Indexed("pk"), IndexesAlone("pk"), indexOnly: true), Is.Zero);
            Assert.That(Pairs(Indexed("pk"), IndexesAlone("ix"), indexOnly: true), Is.EqualTo(1));
            Assert.That(Pairs(Indexed("pk", "ix"), IndexesAlone("ix"), indexOnly: true, off: "B.DropIndexesRemovedFromProduct"), Is.Zero);
            Assert.That(Pairs(WithStatistic(), IndexesAlone(), indexOnly: true), Is.Zero, "an index-only template drops no statistic");
            Assert.That(Pairs(IndexesAlone(), WithStatistic(), indexOnly: true), Is.EqualTo(1), "a full one does");
        });
    }

    [Test]
    public void OneDefinition_IsNoCandidate_WhateverItsQuotingGateLabelOrDelivery()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Pairs(Orders(), Orders()), Is.Zero);
            Assert.That(Pairs(Orders(), Orders(name: "\"orders\"")), Is.Zero);
            Assert.That(Pairs(Orders(), Orders(t => { t.ShouldApplyExpression = "1 = 1"; t.VariantName = "v"; })), Is.Zero);
            Assert.That(Pairs(Orders(), Orders(t => t.DataDelivery.Add(new DataDelivery { ContentFile = "orders.tabledata" }))), Is.Zero);
        });
    }

    [Test]
    public void ADifferenceThatLosesNothing_IsNoCandidate()
    {
        static void AddTwo(PostgreSqlTable table, string first, string second) =>
            table.Columns.AddRange([new PostgreSqlColumn { Name = first, DataType = "text" }, new PostgreSqlColumn { Name = second, DataType = "text" }]);

        Assert.Multiple(() =>
        {
            Assert.That(Pairs(Orders(t => AddTwo(t, "a", "b")), Orders(t => AddTwo(t, "b", "a"))), Is.Zero, "the order of the columns");
            Assert.That(Pairs(Orders(), Orders(t => { t.Description = "Orders"; t.Columns[0].Description = "The key"; })), Is.Zero, "descriptions");
            Assert.That(Pairs(Orders(), Orders(t => { t.DropColumnsRemovedFromProduct = false; t.PreventDrop = true; t.OnlineApply = "PREFER"; t.OldName = "o"; })), Is.Zero, "settings");
        });
    }

    [Test]
    public void AnotherColumnIndexOrType_IsACandidate()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Pairs(Orders(), Orders(t => t.Columns.Add(new PostgreSqlColumn { Name = "note", DataType = "text" }))), Is.EqualTo(1));
            Assert.That(Pairs(Orders(), Orders(t => t.Indexes.Add(new PostgreSqlIndex { Name = "ix", IndexColumns = "id" }))), Is.EqualTo(1));
            Assert.That(Pairs(Orders(), Orders(t => t.Columns[0].DataType = "bigint")), Is.EqualTo(1));
        });
    }

    [Test]
    public void TablesOfTwoNamesOrTwoSchemas_AreNoCandidates()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Pairs(Orders(), Orders(t => t.Columns[0].DataType = "bigint", name: "Orders")), Is.Zero, "PostgreSQL keeps the two spellings apart");
            Assert.That(Pairs(Orders(), Orders(t => t.Columns[0].DataType = "bigint", schema: "sales")), Is.Zero);
        });
    }

    [Test]
    public void ASchemaTemplatesTable_IsComparedInTheSchemaItDeploysTo()
    {
        var perTenant = Orders(schema: "{{SchemaName}}");
        var other = Orders(t => t.Columns[0].DataType = "bigint", schema: "tenant_a");
        Assert.Multiple(() =>
        {
            Assert.That(Pairs(perTenant, other, ownSchema: "tenant_a"), Is.EqualTo(1));
            Assert.That(Pairs(other, perTenant, otherSchema: "tenant_a"), Is.EqualTo(1));
            Assert.That(Pairs(perTenant, other, ownSchema: "tenant_b"), Is.Zero);
            Assert.That(Pairs(perTenant, Orders(schema: "tenant_a"), ownSchema: "tenant_a"), Is.Zero, "one definition once the schema is known");
        });
    }

    [Test]
    public void TheRefusalNamesOneObjectPerDeclaration()
    {
        var pair = TablesDeclaredDifferently.Candidates(Template("A", Orders()), "",
            [(Template("B", Orders(t => t.Columns[0].DataType = "bigint", name: "\"orders\"")), "")], Platform.PostgreSQL, (_, _) => true).Single();

        Assert.That(pair.Select(d => (d.Kind, d.Schema, d.Name)), Is.All.EqualTo(("table", "public", "orders")));
    }
}
