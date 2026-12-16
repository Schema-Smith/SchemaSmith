// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.UnitTests;

[TestFixture]
public class CodePageNamesTests
{
    private const string Tables = """
        [ { "Schema": "[dbo]", "Name": "[Tablo_表]",
            "Columns": [ { "Name": "[Id]", "DataType": "INT" }, { "Name": "[Sütun_Ω]", "DataType": "INT" } ],
            "Indexes": [ { "Name": "[PK_表]", "IndexColumns": "[Id]" } ],
            "ForeignKeys": [ { "Name": "[FK_a]]b]", "Columns": "[Id]", "RelatedTable": "[Other_表]" } ] } ]
        """;

    [Test]
    public void DeclaredNames_AreTheProduct_AndEveryNameInTheTables_Unbracketed()
    {
        var names = CodePageNames.DeclaredNames("Ürün_表", Tables);

        Assert.That(names, Is.EquivalentTo(new[] { "Ürün_表", "dbo", "Tablo_表", "Id", "Sütun_Ω", "PK_表", "FK_a]b" }));
    }

    [Test]
    public void DeclaredNames_OfAnEmptyOrMissingModel_AreTheProductAlone()
    {
        Assert.That(CodePageNames.DeclaredNames("P", ""), Is.EqualTo(new[] { "P" }));
        Assert.That(CodePageNames.DeclaredNames("P", null), Is.EqualTo(new[] { "P" }));
    }

    // A name of ASCII letters alone is the same in every code page, so a package of such names sends nothing to the server.
    [Test]
    public void OnlyNamesWithALetterBeyondAscii_AreChecked()
    {
        var checkedNames = CodePageNames.NeedingCheck(new[] { "Plain", "Größe", "x_表", "Plain" });

        Assert.That(checkedNames, Is.EqualTo(new[] { "Größe", "x_表" }));
    }

    [Test]
    public void TheQuery_RunsInTheTargetDatabase_AndSendsEachNameAsUnicode()
    {
        var sql = CodePageNames.Query("Sales]DB", new[] { "a'b_表" });

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.StartWith("EXEC [Sales]]DB].sys.sp_executesql N'"), "in the target database, whose default collation decides the code page");
            Assert.That(sql, Does.Contain("(N''a''''b_表'')"), "the name as Unicode, its quote escaped once for the literal and once for the statement");
        });
    }

    [Test]
    public void TheQuery_SendsAThousandNamesPerRowList()
    {
        var names = Enumerable.Range(0, 2500).Select(i => $"n{i}_表").ToArray();

        var sql = CodePageNames.Query("d", names);

        Assert.That(sql.Split("UNION ALL").Length, Is.EqualTo(3), "a VALUES list takes at most 1000 rows");
    }

    [Test]
    public void AFoldedName_IsOneWarning_NamingItAndWhatItBecame()
    {
        var lines = CodePageNames.Warnings(new[] { ("Tablo_表", "Tablo_?") });

        Assert.That(lines, Is.EqualTo(new[]
        {
            "Declared name 'Tablo_表' is stored as 'Tablo_?' in this database's code page. Rename it, or deploy to a database with a UTF-8 collation (SQL Server 2019 and later)."
        }));
    }

    [Test]
    public void NamesStoredAlike_ShareOneWarning_NamingEach()
    {
        var lines = CodePageNames.Warnings(new[] { ("Tablo_表", "Tablo_?"), ("Tablo_字", "Tablo_?"), ("Tablo_Ω", "Tablo_?"), ("Sütun_Ω", "Sütun_?") });

        Assert.That(lines, Is.EqualTo(new[]
        {
            "Declared name 'Sütun_Ω' is stored as 'Sütun_?' in this database's code page. Rename it, or deploy to a database with a UTF-8 collation (SQL Server 2019 and later).",
            "Declared names 'Tablo_表', 'Tablo_字' and 'Tablo_Ω' are all stored as 'Tablo_?' in this database's code page. Rename them, or deploy to a database with a UTF-8 collation (SQL Server 2019 and later)."
        }));
    }

    [Test]
    public void TwoNamesStoredAlike_ReadAsBoth()
    {
        var lines = CodePageNames.Warnings(new[] { ("a_表", "a_?"), ("a_字", "a_?") });

        Assert.That(lines.Single(), Does.StartWith("Declared names 'a_表' and 'a_字' are both stored as 'a_?' in"));
    }
}
