// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A deploy refused because another product owns a declared table must leave that table as it found it. The refusal
/// used to come from the modified-table step, after the missing-table step had already renamed the other product's
/// columns and added the refused product's ones.
/// </summary>
[NonParallelizable]
public abstract class OwnershipRefusalSharedTests : ObjectScriptDeployFixture
{
    private const string Owner = "OwnershipRefusalOwner";
    private const string Intruder = "OwnershipRefusalIntruder";
    private const string Table = "ownership_refusal_probe";
    private const string Renamed = "ownership_refusal_renamed";
    private const string Third = "ownership_refusal_third";
    private const string Fifty = "OwnershipRefusalProductWithANameOfFiftyCharacters_";
    protected const string LongName = Fifty + "One";

    private string _productName = Owner;
    protected sealed override string ProductName => _productName;

    /// <summary>The identifier as the engine's packages write it; it also serves in plain SQL, so PostgreSQL leaves the lower-case name bare.</summary>
    protected abstract string Quote(string name);

    /// <summary>The schema the template's tables land in, for INFORMATION_SCHEMA.</summary>
    protected abstract string TableSchema { get; }

    /// <summary>Removes both products' ownership rows, where the engine keeps them outside the table.</summary>
    protected abstract void ClearOwnership(string first, string second);

    /// <summary>False where a table carries its own mark, which goes with it.</summary>
    protected virtual bool OwnershipIsBesideTheTable => true;

    /// <summary>False where a product name in another letter case is another product, which may not declare the table.</summary>
    protected virtual bool ProductNamesIgnoreCase => true;

    /// <summary>How many indexes of this name the probe table has.</summary>
    protected abstract long IndexCount(string index);

    /// <summary>An index over an expression that reads the column, as a JSON index entry, where the engine drops one ahead of a column rename.</summary>
    protected virtual string ExpressionIndex(string column) => "";

    /// <summary>How many indexes named ix_lower the table has, where <see cref="ExpressionIndex"/> declares one.</summary>
    protected virtual long ExpressionIndexCount() => 0;

    [OneTimeTearDown]
    public virtual void LeaveNothingBehind() => DropTableAndOwnership();

    [SetUp]
    public void DropTableAndOwnership()
    {
        Exec($"DROP TABLE IF EXISTS {Quote(Table)}");
        Exec($"DROP TABLE IF EXISTS {Quote(Renamed)}");
        Exec($"DROP TABLE IF EXISTS {Quote(Third)}");
        ClearOwnership(Owner, Intruder);
        ClearOwnership(Owner.ToLowerInvariant(), LongName);
        ClearOwnership(Fifty + "Two", Fifty);
        _productName = Owner;
    }

    protected void WriteTable(string product, string columns, string indexes, string name = Table, string oldName = null, string templateJson = "", string tableJson = "")
    {
        _productName = product;
        WritePackageWith(templateJson, "");
        WriteFile("Tables", $"{name}.json", $$"""
            { "Name": "{{Quote(name)}}",{{(oldName == null ? "" : $" \"OldName\": \"{Quote(oldName)}\",")}}{{tableJson}}
              "Columns": [ { "Name": "{{Quote("id")}}", "DataType": "INT", "Nullable": false }{{columns}} ],
              "Indexes": [ { "Name": "{{Quote($"ix_{name}")}}", "IndexColumns": "{{Quote("id")}}" }{{indexes}} ] }
            """);
    }

    protected long TableCount(string table) => Count(
        $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{TableSchema}' AND TABLE_NAME = '{table}'");

    private long ColumnCount(string column) => Count(
        $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{TableSchema}' AND TABLE_NAME = '{Table}' AND COLUMN_NAME = '{column}'");

    [Test]
    public void ADeployRefusedForAnotherProductsTable_LeavesThatTableAsItWas()
    {
        WriteTable(Owner, $$""", { "Name": "{{Quote("email")}}", "DataType": "VARCHAR(100)", "Nullable": true }""", ExpressionIndex("email"));
        Deploy();
        var expressionIndexes = ExpressionIndexCount();
        // Where the engine declares one, it exists before the refused deploy, so "still there" cannot pass as 0 == 0.
        if (ExpressionIndex("email") != "") Assert.That(expressionIndexes, Is.EqualTo(1), "precondition: the owner's expression index was created");

        WriteTable(Intruder,
            $$""", { "Name": "{{Quote("mail")}}", "OldName": "{{Quote("email")}}", "DataType": "VARCHAR(100)", "Nullable": true }""" +
            $$""", { "Name": "{{Quote("extra")}}", "DataType": "INT", "Nullable": true }""",
            ExpressionIndex("mail"));
        var refused = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Log, Has.Some.Contains("owned by"), "the deploy is refused for the ownership: " + string.Join(" | ", refused.Log));
            Assert.That(ColumnCount("email"), Is.EqualTo(1), "the owner's column keeps its name");
            Assert.That(ColumnCount("mail"), Is.Zero, "the refused rename is not applied");
            Assert.That(ColumnCount("extra"), Is.Zero, "the refused product's column is not added");
            Assert.That(ExpressionIndexCount(), Is.EqualTo(expressionIndexes), "the owner's expression index is still there");
        });
    }

    // The check looked the table up by its declared name only, which a rename has not created yet: the other product's
    // table was renamed and converged, and only the next deploy was refused.
    [Test]
    public void ADeployRefusedForAnotherProductsTable_DeclaredUnderANewName_LeavesItUnrenamed()
    {
        WriteTable(Owner, "", "");
        Deploy();

        WriteTable(Intruder, "", "", Renamed, Table);
        var refused = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Log, Has.Some.Contains("owned by"), "the deploy is refused for the ownership: " + string.Join(" | ", refused.Log));
            Assert.That(TableCount(Table), Is.EqualTo(1), "the owner's table keeps its name");
            Assert.That(TableCount(Renamed), Is.Zero, "the refused rename is not applied");
        });
    }

    // Where ownership is a row beside the table rather than a mark on it, the row outlived a table dropped by hand, and
    // the next product to declare the name was refused for a table nobody had.
    [TestCase(false)]
    [TestCase(true)]
    public void ATableItsOwnerDeployedAndSomeoneDroppedByHand_IsFreeForAnotherProduct(bool declaredAsARename)
    {
        var extra = $$""", { "Name": "{{Quote("ix_extra")}}", "IndexColumns": "{{Quote("id")}}" }""";
        WriteTable(Owner, "", extra);
        Deploy();
        Exec($"DROP TABLE {Quote(Table)}");

        WriteTable(Intruder, "", extra, Table, declaredAsARename ? Renamed : null);
        var preview = Deploy(whatIf: true);
        Assert.That(TableCount(Table), Is.Zero, "precondition: the preview created nothing");
        var deploy = Deploy();
        const string clears = "no longer exists: creating it clears the ownership record of product [" + Owner + "]";
        Assert.That(preview.Log.Count(l => l != null && l.Contains(clears)), Is.EqualTo(OwnershipIsBesideTheTable ? 1 : 0), "the preview says whose record the deploy clears");
        Assert.That(deploy.Log.Count(l => l != null && l.Contains(clears)), Is.EqualTo(OwnershipIsBesideTheTable ? 1 : 0), "and so does the deploy");
        Assert.That(TableCount(Table), Is.EqualTo(1), "the second product's table is created");
        Assert.That(IndexCount("ix_extra"), Is.EqualTo(1), "precondition: with its index");

        // The index is the second product's too: removed from its package, it goes.
        WriteTable(Intruder, "", "");
        Deploy();
        Assert.That(IndexCount("ix_extra"), Is.Zero, "the index was still recorded as the first product's");

        // And the first product, whose package no longer has the table, leaves it alone.
        WriteTable(Owner, "", "", Renamed);
        Deploy();
        Assert.That(TableCount(Table), Is.EqualTo(1), "the first product dropped the second product's table");

        // It is guarded again.
        WriteTable(Owner, "", "");
        Assert.That(Deploy(expectSuccess: false).Log, Has.Some.Contains("owned by"), "the first product is now the one refused");
    }

    // The recorded owner was compared by the database's collation, and on SQL Server by its first 50 characters, so each
    // of two such products dropped the other's table as removed from its own package.
    [TestCase(Owner, "ownershiprefusalowner")]
    [TestCase(LongName, Fifty + "Two")]
    public void TwoProductsWithNearlyTheSameName_EachDropOnlyTheirOwnTables(string first, string second)
    {
        WriteTable(first, "", "");
        Deploy(dropRemovedTables: true);
        WriteTable(second, "", "", Renamed);
        var secondDeploy = Deploy(dropRemovedTables: true);
        Assert.That(TableCount(Table), Is.EqualTo(1), "the second product dropped the first one's table: " + string.Join(" | ", secondDeploy.Log));

        WriteTable(first, "", "", Third);
        Deploy(dropRemovedTables: true);
        Assert.Multiple(() =>
        {
            Assert.That(TableCount(Renamed), Is.EqualTo(1), "the first product dropped the second one's table");
            Assert.That(TableCount(Table), Is.Zero, "a table its own product no longer declares is still dropped");
        });
    }

    // A product whose name is written in another case goes on with the tables it declares, and owns them under the new spelling.
    [Test]
    public void AProductNameInAnotherCase_TakesOverTheTablesItDeclares()
    {
        WriteTable(Owner, "", "");
        Deploy(dropRemovedTables: true);

        WriteTable(Owner.ToLowerInvariant(), "", "");
        if (!ProductNamesIgnoreCase)
        {
            Assert.That(Deploy(expectSuccess: false).Log, Has.Some.Contains("owned by"), "another case is another product here");
            return;
        }
        Deploy(dropRemovedTables: true);

        WriteTable(Owner.ToLowerInvariant(), "", "", Renamed);
        Deploy(dropRemovedTables: true);
        Assert.That(TableCount(Table), Is.Zero, "the table was recorded under the new spelling, so leaving the package drops it");
    }

    // The record cannot say whether the table is this product's under its old spelling or another product's, so it stays.
    [Test]
    public void ATableRemovedWhileTheProductNameChangesCase_StaysAndTheLogNamesIt()
    {
        WriteTable(Owner, "", "");
        Deploy(dropRemovedTables: true);

        WriteTable(Owner.ToLowerInvariant(), "", "", Renamed);
        var preview = Deploy(whatIf: true, dropRemovedTables: true);
        var deploy = Deploy(dropRemovedTables: true);

        Assert.That(TableCount(Table), Is.EqualTo(1), "the table stays: " + string.Join(" | ", deploy.Log));
        foreach (var run in new[] { preview, deploy })
            Assert.That(run.Log.Count(l => l != null && l.Contains("Kept table") && l.Contains(Table) && l.Contains($"[{Owner}]")),
                Is.EqualTo(ProductNamesIgnoreCase ? 1 : 0), "the log names the kept table and its recorded product: " + string.Join(" | ", run.Log));
    }

    protected string ExtraIndex => $$""", { "Name": "{{Quote("ix_extra")}}", "IndexColumns": "{{Quote("id")}}" }""";

    // Two products that differ only in letter case may both declare a table, each with an index of its own.
    [TestCase(false)]
    [TestCase(true)]
    public void AnIndexRecordedForAnotherSpellingOfTheProduct_IsDroppedOnlyOnceThisOneHasDeclaredIt(bool indexOnly)
    {
        if (!ProductNamesIgnoreCase) Assert.Pass("another case is another product here, which may not declare the table");
        var template = indexOnly ? ", \"IndexOnlyTableQuenches\": true" : "";
        var respelled = Owner.ToLowerInvariant();
        WriteTable(Owner, "", ExtraIndex);
        Deploy();

        WriteTable(respelled, "", "", templateJson: template);
        var preview = Deploy(whatIf: true);
        var deploy = Deploy();
        Assert.That(IndexCount("ix_extra"), Is.EqualTo(1), "the index is recorded for the other spelling: " + string.Join(" | ", deploy.Log));
        foreach (var run in new[] { preview, deploy })
            Assert.That(run.Log.Count(l => l != null && l.Contains("Kept index") && l.Contains("ix_extra") && l.Contains($"[{Owner}]")), Is.EqualTo(1),
                "the log names the kept index and its recorded product: " + string.Join(" | ", run.Log));

        WriteTable(respelled, "", ExtraIndex, templateJson: template);
        var declared = Deploy();
        Assert.That(declared.Log.Count(l => l != null && l.Contains("Kept index")), Is.Zero, "a declared index is not one left behind");
        WriteTable(respelled, "", "", templateJson: template);
        Deploy();
        Assert.That(IndexCount("ix_extra"), Is.Zero, "declared under the new spelling, then removed");
    }

    // A rebuild carries only the indexes the package declares, so one that stays has to stop it.
    [Test]
    public void ARebuildThatWouldLoseAnIndexRecordedForAnotherSpellingOfTheProduct_IsRefused()
    {
        string Quantity(string type) => $$""", { "Name": "{{Quote("qty")}}", "DataType": "{{type}}", "Nullable": true }""";
        if (!ProductNamesIgnoreCase) Assert.Pass("another case is another product here, which may not declare the table");
        WriteTable(Owner, Quantity("INT"), ExtraIndex);
        Deploy();

        WriteTable(Owner.ToLowerInvariant(), Quantity("BIGINT"), "", tableJson: " \"RebuildPolicy\": { \"Mode\": \"ALWAYS\" },");
        var refused = Deploy(expectSuccess: false, dropUnknownIndexes: true);

        Assert.That(refused.Log, Has.Some.Contains("Table rebuild refused").And.Contains("ix_extra"), string.Join(" | ", refused.Log));
        Assert.That(IndexCount("ix_extra"), Is.EqualTo(1), "the index is still there");
    }

    // An index this product created and no longer declares is DropIndexesRemovedFromProduct's to drop, in a rebuild too.
    [TestCase(true)]
    [TestCase(false)]
    public void ARebuildFollowsTheSettingForAnIndexTheProductNoLongerDeclares(bool dropsRemoved)
    {
        string Quantity(string type) => $$""", { "Name": "{{Quote("qty")}}", "DataType": "{{type}}", "Nullable": true }""";
        WriteTable(Owner, Quantity("INT"), ExtraIndex);
        Deploy();

        WriteTable(Owner, Quantity("BIGINT"), "",
            tableJson: $" \"RebuildPolicy\": {{ \"Mode\": \"ALWAYS\" }}, \"DropIndexesRemovedFromProduct\": {(dropsRemoved ? "true" : "false")},");
        var run = Deploy(expectSuccess: dropsRemoved, dropUnknownIndexes: !dropsRemoved);

        Assert.That(IndexCount("ix_extra"), Is.EqualTo(dropsRemoved ? 0 : 1), string.Join(" | ", run.Log));
        Assert.That(run.Log.Count(l => l != null && l.Contains("Table rebuild refused") && l.Contains("ix_extra")), dropsRemoved ? Is.Zero : Is.Positive,
            string.Join(" | ", run.Log));
    }

    // The renamed table kept the first product's record, and that product's next deploy dropped it as removed.
    [Test]
    public void ATableRenamedByAnotherSpellingOfTheProduct_IsThatOnesFromThenOn()
    {
        if (!ProductNamesIgnoreCase) Assert.Pass("another case is another product here, which may not declare the table");
        WriteTable(Owner, "", "");
        Deploy(dropRemovedTables: true);
        Exec($"INSERT INTO {Quote(Table)} ({Quote("id")}) VALUES (7)");

        WriteTable(Owner.ToLowerInvariant(), "", "", Renamed, Table);
        Deploy(dropRemovedTables: true);
        Assert.That(TableCount(Table), Is.Zero, "setup: the rename ran");

        WriteTable(Owner, "", "");
        var first = Deploy(dropRemovedTables: true);
        Assert.That(TableCount(Renamed), Is.EqualTo(1), "the first product dropped the second one's table: " + string.Join(" | ", first.Log));
        Assert.That(Count($"SELECT COUNT(*) FROM {Quote(Renamed)}"), Is.EqualTo(1), "with its row");
    }

    [Test]
    public void ATableDeclaredAsARenameOfOneSomeoneDroppedByHand_IsCreatedForAnotherProduct()
    {
        WriteTable(Owner, "", "");
        Deploy();
        Exec($"DROP TABLE {Quote(Table)}");

        WriteTable(Intruder, "", "", Renamed, Table);
        Deploy();

        Assert.That(TableCount(Renamed), Is.EqualTo(1), "the old name's owner no longer has a table to protect");
    }
}
