// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A table that cannot be opened (here a MERGE table whose underlying table is gone; a lost tablespace or an engine no
/// longer loaded behaves the same) reads on MariaDB and MySQL 5.7 like a table another session's DDL holds. The deploy
/// waited for it as "being changed by another session" and then failed on its open error, where released versions read
/// past it. Now a table the deploy does not act on is left alone and read past, and one it does act on stops
/// the target, named with the engine's error. It is never taken as absent.
/// </summary>
[NonParallelizable]
public abstract class UnopenableTableSharedTests : ObjectScriptDeployFixture
{
    private const string Tables = "Tables";

    [SetUp]
    public void MakeABrokenTable()
    {
        DropAll();
        Exec($"CREATE TABLE `{MainDb}`.uo_part (id INT) ENGINE=MyISAM");
        Exec($"CREATE TABLE `{MainDb}`.uo_broken (id INT) ENGINE=MRG_MyISAM UNION=(`{MainDb}`.uo_part)");
        Exec($"DROP TABLE `{MainDb}`.uo_part");
    }

    [TearDown]
    public void DropAll()
    {
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.uo_broken");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.uo_part");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.uo_other");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ProductName = '{ProductName}' AND ObjectName LIKE 'uo\\_%'");
    }

    private static IEnumerable<string> Lines(DeployResult r, string text) => r.Log.Where(l => l != null && l.Contains(text));

    [Test]
    public void ABrokenTableTheDeployDoesNotActOn_IsLeftAlone_AndTheDeployGoesOn()
    {
        WritePackage("");
        WriteFile(Tables, "uo_other.json", """{ "Name": "uo_other", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false } ] }""");

        var result = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Is.Null, "the deploy stopped on a table it does not act on");
            Assert.That(Lines(result, "is being changed by another session"), Is.Empty, "a broken table was announced as one another session is changing");
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'uo_other'"), Is.EqualTo(1), "the declared table was deployed");
            // No key joins it to a declared table, so it is left out of the reads like a held table the deploy cannot act on.
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'uo_broken'"), Is.EqualTo(1),
                "the broken table was left as it was");
        });
    }

    [Test]
    public void ABrokenTableThePackageDeclares_StopsTheTarget_NamingItAndTheEnginesError()
    {
        if (!SkipsUnderDdl)
            Assert.Ignore("This engine opens the table to compare it and reports its error as any failed step; the skip this test is about is MariaDB's and MySQL 5.7's.");
        WritePackage("");
        WriteFile(Tables, "uo_broken.json", """{ "Name": "uo_broken", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": true } ] }""");

        var result = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error ?? "(the target did not stop)", Does.Contain("uo_broken cannot be opened").And.Contain("The package declares it")
                .And.Contain("Unable to open underlying table"));
            Assert.That(Lines(result, "is being changed by another session"), Is.Empty, "a broken table was announced as one another session is changing");
            Assert.That(Lines(result, "CREATE TABLE"), Is.Empty, "the broken table was taken as absent");
        });
    }

    // A broken table the product owns but no longer declares is one a drop by absence acts on, so it is not read past.
    [Test]
    public void ABrokenTableTheProductOwnsAndNoLongerDeclares_IsNotReadPast()
    {
        if (!SkipsUnderDdl)
            Assert.Ignore("This engine opens the table to compare it and reports its error as any failed step; the skip this test is about is MariaDB's and MySQL 5.7's.");
        WritePackage("");
        WriteFile(Tables, "uo_other.json", """{ "Name": "uo_other", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false } ] }""");
        Exec($"INSERT INTO `{MainDb}`.SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName) VALUES ('{ProductName}', 'Main', '{MainDb}', 'TABLE', 'uo_broken')");

        var result = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error ?? "(the target did not stop)", Does.Contain("uo_broken cannot be opened").And.Contain("This product deployed it")
                .And.Contain("Unable to open underlying table"));
            Assert.That(Lines(result, "is being changed by another session"), Is.Empty, "a broken table was announced as one another session is changing");
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'uo_broken'"), Is.EqualTo(1),
                "the broken table was dropped without being read");
        });
    }

    // MariaDB and MySQL 5.7 skip, in a catalog read, a table they cannot open; MySQL 8.0's data dictionary does not.
    private bool SkipsUnderDdl =>
        Platform == Platform.MariaDb || (Scalar("SELECT VERSION()")?.ToString() ?? "").StartsWith("5.", System.StringComparison.Ordinal);
}
