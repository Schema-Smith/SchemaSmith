// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class NullKeyDeliveryTests : NullKeyDeliverySharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string ConfigPrefix => "MySQL";
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string SchemaOrDb => MainDb;
    protected override string NumberedColumn => "{ \"Name\": \"n\", \"DataType\": \"INT\", \"Nullable\": false, \"AutoIncrement\": true }";
    protected override string Table(string name) => $"`{MainDb}`.`{Prefix}{name}`";

    [SetUp]
    public void RequireDelivery()
    {
        if (TestContext.CurrentContext.Test.MethodName == nameof(TheStatementsForThisServer_AreTheOnesOfItsLine)) return;   // it asks for the refusal
        if (Count("SELECT CAST(SUBSTRING_INDEX(VERSION(), '.', 1) AS UNSIGNED)") < 8)
            Assert.Ignore("Data delivery requires MySQL 8.0 (JSON_TABLE); this target downgrades it.");
    }

    protected override string ComparedWithEquals(string script) => script.Edited("Target.`id` <=> ", "Target.`id` = ");

    [Test]
    public void AVectorMatchColumn_FindsItsRow([Values] bool byScript, [Values] bool uniqueIndexOnU)
    {
        if (Count("SELECT CAST(SUBSTRING_INDEX(VERSION(), '.', 1) AS UNSIGNED)") < 9) Assert.Ignore("VECTOR arrived in MySQL 9.0.");
        DeliverByAVector(byScript, uniqueIndexOnU);
    }

    [Test]
    public void TheStatementsForThisServer_AreTheOnesOfItsLine() => TheStatementsForThisServer_AreThoseOfItsLine();

    [Test]
    public void ARowUnderAPrefixIndex_IsFound_AndNotStoredAgain([Values] bool byScript, [Values("Insert/Update", "Insert/Update/Delete")] string mergeType, [Values("c", "a,c")] string key) =>
        ARowUnderAPrefixIndex_IsFound(byScript, mergeType, key);

    [TestCase(true, 1, false)]
    [TestCase(false, 5, false)]
    [TestCase(true, 3, true)]
    public void ASmallFileForALargeTable_IsDeliveredFast(bool indexOnTheKey, double seconds, bool statisticsOfAnEmptyTable) =>
        ASmallFile_IntoALargeTable(indexOnTheKey, seconds, statisticsOfAnEmptyTable);

    [Test]
    public void AScriptWrittenUnderAWholeIndex_FindsItsRowsUnderAPrefixIndex([Values] bool tokenized, [Values] bool manyRows) =>
        AScriptWrittenUnderAWholeIndex_FindsItsRowsUnderAPrefixIndex(tokenized, manyRows, null);

    [Test]
    public void APreviewThatCannotCompareAScriptsRows_WarnsOfIt([Values(0, 60)] int others) => APreviewThatCannotCheckAScript_SaysSo(others);

    // The server is told to use the index, and must still compare the whole key. A hidden index cannot be named.
    [Test]
    public void AnIndexOfThisKind_ChangesNoRowThatIsFound([Values("", "(c)", "(c(3))", "(c DESC, x)", "FULLTEXT", "invisible")] string kind, [Values] bool byScript) =>
        DeliverUnderAnIndex(kind switch { "" => "", "FULLTEXT" => $"CREATE FULLTEXT INDEX ix_nkd_c ON {Table("t")} (c)", "invisible" => $"CREATE INDEX ix_nkd_c ON {Table("t")} (c) INVISIBLE", _ => $"CREATE INDEX ix_nkd_c ON {Table("t")} {kind}" }, byScript);

    [Test]
    public void RowsThatReferenceTheirOwnTable_AndDifferInNothingElse_KeepTheirReferences([Values("Insert", "Insert/Update")] string mergeType, [Values] bool ownPrimaryKey, [Values] bool unique) =>
        RowsThatReferenceTheirOwnTable_AndDifferInNothingElse(mergeType, ownPrimaryKey, unique);

    protected override void ChangeTheValueOfANewKid() =>
        Exec($"CREATE TRIGGER `{MainDb}`.nkd_kid_v BEFORE INSERT ON {Table("kid")} FOR EACH ROW SET NEW.v = IF(NEW.v = 20, 21, NEW.v)");

    protected override void LogWritesToTheRowWithoutAKey()
    {
        Exec($"CREATE TABLE {Table("log")} (w INT)");
        foreach (var (write, row) in new[] { ("INSERT", "NEW"), ("UPDATE", "NEW"), ("DELETE", "OLD") })
            Exec($"CREATE TRIGGER `{MainDb}`.nkd_{write} AFTER {write} ON {Table("t")} FOR EACH ROW INSERT INTO {Table("log")} SELECT {row}.w FROM DUAL WHERE {row}.id IS NULL");
    }
}
