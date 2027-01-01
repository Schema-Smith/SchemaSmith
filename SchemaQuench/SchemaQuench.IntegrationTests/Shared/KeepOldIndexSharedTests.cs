// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A changed index the server refuses, on MySQL and MariaDB. The deploy used to drop the old one in an earlier step, so the
/// refusal left the table with neither. And a missing index next to another over the same columns, which was taken for a rename.
/// </summary>
[NonParallelizable]
public abstract class KeepOldIndexSharedTests : ObjectScriptDeployFixture
{
    private const string Table = "koi_part";
    protected abstract bool HasFunctionalIndexes { get; }

    [SetUp]
    [TearDown]
    public void DropIt() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`");

    private void Write(bool indexOnly, string indexes, string fullText = "")
    {
        WritePackageWith(indexOnly ? ", \"IndexOnlyTableQuenches\": true" : "", "");
        WriteFile("Tables", Table + ".json", $$"""
            { "Name": "{{Table}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "title", "DataType": "VARCHAR(100)", "Nullable": true },
                           { "Name": "body", "DataType": "VARCHAR(4000)", "Nullable": true }, { "Name": "n", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }{{(indexes == "" ? "" : ", " + indexes)}} ],
              "FullTextIndexes": [ {{fullText}} ] }
            """);
    }

    private static string Plain(string name, string columns, string more = "") => $$"""{ "Name": "{{name}}", "IndexColumns": "{{columns}}"{{more}} }""";
    private static string FullText(string columns, string more = "") => $$"""{ "Name": "ft_koi", "Columns": "{{columns}}"{{more}} }""";

    private string Index(string name) =>
        Scalar($"SELECT CONCAT(MIN(INDEX_TYPE), ' ', GROUP_CONCAT(COALESCE(COLUMN_NAME, 'expression') ORDER BY SEQ_IN_INDEX), ' ', MIN(INDEX_COMMENT)) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND INDEX_NAME = '{name}'")?.ToString()?.Trim() ?? "";

    private void ATableWithARow(bool indexOnly, string indexes, string fullText = "")
    {
        Write(false, indexes, fullText);
        Deploy();
        Exec($"INSERT INTO `{MainDb}`.`{Table}` (id, title, body, n) VALUES (1, 'abc', 'some words', 1)");
        if (indexOnly) Write(true, indexes, fullText);
    }

    [Test]
    public void AChangedIndexTheServerRefuses_LeavesTheOldOne([Values] bool indexOnly, [Values("plain", "functional", "full-text")] string kind)
    {
        if (kind == "functional" && !HasFunctionalIndexes) Assert.Ignore("This server has no functional indexes.");
        var fullText = kind == "full-text";
        var name = fullText ? "ft_koi" : "ix_koi";
        ATableWithARow(indexOnly, fullText ? "" : Plain("ix_koi", "title"), fullText ? FullText("title") : "");
        var old = Index(name);

        // A column named twice, a value that is no number, a full-text index on a number.
        Write(indexOnly, fullText ? "" : Plain("ix_koi", kind == "plain" ? "title,title" : "(CAST(title AS SIGNED))"), fullText ? FullText("title,n") : "");
        var refused = Deploy(expectSuccess: false);
        Assert.That(refused.Failure, Is.Not.Null, string.Join(" | ", refused.Log));
        Assert.That(Index(name), Is.EqualTo(old), refused.Failure.Error);

        Write(indexOnly, fullText ? "" : Plain("ix_koi", "title,n"), fullText ? FullText("title,body") : "");
        Deploy();
        Assert.That(Index(name), Is.EqualTo(fullText ? "FULLTEXT title,body" : "BTREE title,n"));
    }

    [Test]
    public void AChangedIndex_IsReplaced_AndTheNextDeployChangesNothing([Values] bool indexOnly)
    {
        ATableWithARow(indexOnly, Plain("ix_koi", "title") + ", " + Plain("ix_koi_note", "n"), FullText("title"));

        Write(indexOnly, Plain("ix_koi", "n,title") + ", " + Plain("ix_koi_note", "n", ", \"Comment\": \"why\""), FullText("title", ", \"Comment\": \"words\""));
        var preview = Deploy(whatIf: true);
        var deployed = Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(Index("ix_koi"), Is.EqualTo("BTREE n,title"));
            Assert.That(Index("ix_koi_note"), Is.EqualTo("BTREE n why"));
            Assert.That(Index("ft_koi"), Is.EqualTo("FULLTEXT title words"));
            foreach (var index in new[] { "ix_koi", "ix_koi_note", "ft_koi" })
            {
                Assert.That(Actions(preview, index), Is.EqualTo("wouldCreate,wouldDrop"), index);
                Assert.That(Actions(deployed, index), Is.EqualTo("created,dropped"), index);
            }
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.`{Table}` WHERE MATCH(title) AGAINST ('abc')"), Is.EqualTo(1), "the stored row is in the full-text index");
        });

        var again = Deploy();
        Assert.That(again.Audit.Where(a => a.ObjectName.StartsWith(Table)), Is.Empty);
    }

    // Both engines apply nothing when one ALTER drops an index and adds it again with only its visibility changed.
    [Test]
    public void AChangedVisibility_IsApplied_BothWays([Values] bool indexOnly)
    {
        if (Count($"SELECT `{MainDb}`.SchemaSmith_SupportsInvisibleIndex()") == 0) Assert.Ignore("This server has no invisible indexes.");
        static string Both(string more) => Plain("ix_koi", "title", more) + ", " + Plain("uq_koi", "n", ", \"Unique\": true" + more);
        ATableWithARow(indexOnly, Both(""));
        foreach (var visible in new[] { 0, 1 })
        {
            Write(indexOnly, Both(visible == 0 ? ", \"Visible\": false" : ""));
            var preview = Deploy(whatIf: true);
            var deployed = Deploy();
            foreach (var index in new[] { "ix_koi", "uq_koi" })
            {
                Assert.That(Count($"SELECT `{MainDb}`.SchemaSmith_IndexIsVisible('{MainDb}', '{Table}', '{index}')"), Is.EqualTo(visible), index);
                Assert.That(preview.Log, Has.Some.Contains($"ALTER INDEX `{index}`"));
                Assert.That(Actions(deployed, index), Is.EqualTo("created,dropped"), index);
            }
            Assert.That(Deploy().Audit.Where(a => a.ObjectName.StartsWith(Table)), Is.Empty);
        }

        // Together with another change it goes with that change's own statement.
        Write(indexOnly, Plain("ix_koi", "title,n", ", \"Visible\": false") + ", " + Plain("uq_koi", "n", ", \"Unique\": true, \"Comment\": \"c\", \"Visible\": false"));
        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(Index("ix_koi"), Is.EqualTo("BTREE title,n"));
            Assert.That(Index("uq_koi"), Is.EqualTo("BTREE n c"));
            foreach (var index in new[] { "ix_koi", "uq_koi" })
                Assert.That(Count($"SELECT `{MainDb}`.SchemaSmith_IndexIsVisible('{MainDb}', '{Table}', '{index}')"), Is.EqualTo(0), index);
        });
    }

    // Two indexes over one column: with one of them gone, the other is still declared and keeps its name.
    [Test]
    public void AMissingIndex_DoesNotTakeTheNameOfADeclaredOneOverTheSameColumns([Values] bool indexOnly, [Values] bool fullText)
    {
        var indexes = Plain("ix_koi", "title") + (fullText ? "" : ", " + Plain("ix_koi_other", "title", ", \"Comment\": \"other\""));
        ATableWithARow(indexOnly, indexes, fullText ? FullText("title") : "");
        Exec($"DROP INDEX ix_koi ON `{MainDb}`.`{Table}`");

        var deployed = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Index("ix_koi"), Is.EqualTo("BTREE title"));
            Assert.That(fullText ? Index("ft_koi") : Index("ix_koi_other"), Is.EqualTo(fullText ? "FULLTEXT title" : "BTREE title other"));
            Assert.That(deployed.Audit.Where(a => a.ObjectName.StartsWith(Table)).Select(a => $"{a.ObjectName} {a.Action}"), Is.EqualTo(new[] { $"{Table}.ix_koi created" }));
        });
    }

    // A full-text index the package dropped for an ordinary one of another name is not that index renamed.
    [Test]
    public void AnOrdinaryIndexInPlaceOfAFullTextOne_IsCreated_NotRenamed([Values] bool indexOnly)
    {
        ATableWithARow(indexOnly, "", FullText("title"));
        Write(indexOnly, Plain("ix_koi", "title"));

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Index("ix_koi"), Is.EqualTo("BTREE title"));
            Assert.That(Index("ft_koi"), Is.Empty);
        });
    }

    [Test]
    public void AnIndexThatChangesItsKind_UnderTheSameName_IsReplaced([Values] bool indexOnly, [Values] bool toFullText)
    {
        void Declare(bool write, bool fullText)
        {
            var (ordinary, full) = fullText ? ("", FullText("title")) : (Plain("ft_koi", "title"), "");
            if (write) Write(indexOnly, ordinary, full);
            else ATableWithARow(indexOnly, ordinary, full);
        }
        Declare(false, !toFullText);
        Declare(true, toFullText);

        var preview = Deploy(whatIf: true);
        var deployed = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Index("ft_koi"), Is.EqualTo(toFullText ? "FULLTEXT title" : "BTREE title"));
            Assert.That(Actions(preview, "ft_koi"), Is.EqualTo("wouldCreate,wouldDrop"));
            Assert.That(Actions(deployed, "ft_koi"), Is.EqualTo("created,dropped"));
        });
        Assert.That(Deploy().Audit.Where(a => a.ObjectName.StartsWith(Table)), Is.Empty);
    }

    private static string Actions(DeployResult result, string index) =>
        string.Join(",", result.Audit.Where(a => a.ObjectName == $"{Table}.{index}").Select(a => a.Action).OrderBy(a => a));
}
