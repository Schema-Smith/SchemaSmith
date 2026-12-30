// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Npgsql;
using NSubstitute;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.UnitTests;

[TestFixture]
public class DuplicateDeclarationsTests
{
    private static DeclaredObject Declared(string name, string kind = "table", string schema = null, object owner = null, string file = "a.json", params string[] gates) =>
        new(kind, owner, owner == null ? null : "table t", schema, name, file, gates);

    private static string[] Groups(Platform platform, params DeclaredObject[] declared) =>
        DuplicateDeclarations.Candidates(declared, platform).Select(g => string.Join("+", g.Select(d => d.Name))).ToArray();

    [Test]
    public void ASpellingSomeServerFolds_IsACandidate([Values(Platform.SqlServer, Platform.MySQL, Platform.MariaDb)] Platform platform) =>
        Assert.That(Groups(platform, Declared("Nme"), Declared("nme"), Declared("Nmé"), Declared("other"), Declared("Nme "), Declared("NMe", kind: "sequence")),
            Is.EqualTo(new[] { "Nme+nme+Nmé+Nme " }));

    [Test]
    public void OnPostgreSql_OnlyTheSameSpellingOrTheSameFirst63Bytes_IsACandidate()
    {
        var name = new string('a', 63);
        Assert.That(Groups(Platform.PostgreSQL, Declared("Nme"), Declared("nme"), Declared("Nmé"), Declared("x"), Declared("x"), Declared(name + "b"), Declared(name + "c")),
            Is.EqualTo(new[] { "x+x", $"{name}b+{name}c" }));
    }

    [Test]
    public void OnPostgreSql_NamesCutBeforeALetterThatDoesNotFit_AreCandidates()
    {
        var name = new string('a', 62);
        Assert.That(Groups(Platform.PostgreSQL, Declared(name + "é"), Declared(name + "Ł")), Is.EqualTo(new[] { $"{name}é+{name}Ł" }));
    }

    [Test]
    public void NamesInTwoSchemasOrTwoOwners_AreNotCandidates()
    {
        object one = new(), two = new();
        Assert.That(Groups(Platform.SqlServer, Declared("a", schema: "x"), Declared("a", schema: "y"), Declared("ix", "index", owner: one), Declared("ix", "index", owner: two)), Is.Empty);
    }

    /// <summary>Answers each statement with what <paramref name="answer"/> says, and keeps the statements.</summary>
    private static (IDbCommand Command, List<string> Asked) Server(Func<string, object> answer)
    {
        var asked = new List<string>();
        var command = Substitute.For<IDbCommand>();
        command.ExecuteScalar().Returns(_ =>
        {
            asked.Add(command.CommandText);
            return answer(command.CommandText);
        });
        return (command, asked);
    }

    private static List<string> Messages(IDbCommand command, Platform platform, params DeclaredObject[] declared) =>
        DuplicateDeclarations.Messages(command, platform, 16, DuplicateDeclarations.Candidates(declared, platform), g => g.Replace("{{V}}", "16"));

    [Test]
    public void TwoIdenticalDeclarations_AreNamedWithBothFiles_WithoutAskingTheServer()
    {
        var (command, asked) = Server(_ => throw new InvalidOperationException("nothing to ask"));

        Assert.That(Messages(command, Platform.SqlServer, Declared("T", schema: "dbo", file: "a.json"), Declared("T", schema: "dbo", file: "b.json")),
            Is.EqualTo(new[] { "table 'dbo.T' is declared 2 times: a.json, b.json" }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void AGateThatLetsBothThrough_IsPartOfTheMessage_AndEachGateIsAskedOnce()
    {
        var (command, asked) = Server(_ => 1);

        var messages = Messages(command, Platform.SqlServer, Declared("T", file: "a.json", gates: "SELECT {{V}} > 1"), Declared("T", file: "b.json", gates: "SELECT {{V}} > 1"));

        Assert.That(messages, Has.Count.EqualTo(1));
        Assert.That(messages[0], Does.Contain("a.json (its ShouldApplyExpression is true here: SELECT {{V}} > 1)"));
        Assert.That(asked, Is.EqualTo(new[] { "SELECT CASE WHEN NOT (16 > 1) THEN 0 ELSE 1 END" }));
    }

    [Test]
    public void ADeclarationWhoseGateIsFalseHere_IsNotADuplicate()
    {
        var (command, _) = Server(sql => sql.Contains("off") ? 0 : 1);
        Assert.That(Messages(command, Platform.SqlServer, Declared("T", gates: "on"), Declared("T", gates: "off")), Is.Empty);
    }

    [Test]
    public void AGateThatCannotBeEvaluatedYet_LeavesItsDeclarationOut()
    {
        var (command, _) = Server(_ => throw new NpgsqlException("relation \"flags\" does not exist"));
        Assert.That(Messages(command, Platform.PostgreSQL, Declared("T"), Declared("T", gates: "EXISTS (SELECT 1 FROM flags)")), Is.Empty);
    }

    [Test]
    public void SpellingsTheServerKeepsApart_AreNotDuplicates_AndThreeSpellingsMakeOneMessage()
    {
        var (apart, _) = Server(_ => 0);
        Assert.That(Messages(apart, Platform.SqlServer, Declared("T"), Declared("t")), Is.Empty);

        var (one, _) = Server(_ => 1);
        var messages = Messages(one, Platform.SqlServer, Declared("T"), Declared("t"), Declared("T"));
        Assert.That(messages, Has.Count.EqualTo(1));
        Assert.That(messages[0], Does.StartWith("table 'T' and 't', which this server reads as one name, is declared 3 times"));
    }

    // A NULL gate leaves an event out of the deploy, and lets a table in.
    [TestCase("table", "SELECT CASE WHEN NOT (g) THEN 0 ELSE 1 END")]
    [TestCase("event", "SELECT CASE WHEN (g) THEN 1 ELSE 0 END")]
    [TestCase("sequence", "SELECT CASE WHEN (g) THEN 1 ELSE 0 END")]
    public void AGateIsAskedAsItsOwnStepAsksIt(string kind, string expected)
    {
        var (command, asked) = Server(_ => 1);
        Messages(command, Platform.MariaDb, Declared("T", kind, gates: "g"), Declared("T", kind, gates: "g"));
        Assert.That(asked, Is.EqualTo(new[] { expected }));
    }

    [TestCase(Platform.SqlServer, 16, "index", "SELECT CASE WHEN N'a''b' = N'A''b' COLLATE CATALOG_DEFAULT THEN 1 ELSE 0 END")]
    [TestCase(Platform.SqlServer, 10, "index", "SELECT CASE WHEN N'a''b' = N'A''b' COLLATE DATABASE_DEFAULT THEN 1 ELSE 0 END")]
    [TestCase(Platform.PostgreSQL, 17, "index", "SELECT CASE WHEN 'a''b'::name = 'A''b'::name THEN 1 ELSE 0 END")]
    [TestCase(Platform.MySQL, 800, "foreign key", "SELECT CASE WHEN CONVERT('a''b' USING utf8mb4) = CONVERT('A''b' USING utf8mb4) COLLATE utf8mb4_general_ci THEN 1 ELSE 0 END")]
    [TestCase(Platform.MySQL, 507, "foreign key", "SELECT CASE WHEN LOWER(CONVERT('a''b' USING utf8mb4)) = LOWER(CONVERT('A''b' USING utf8mb4)) COLLATE utf8mb4_bin THEN 1 ELSE 0 END")]
    [TestCase(Platform.MariaDb, 11, "foreign key", "SELECT CASE WHEN LOWER(CONVERT('a''b' USING utf8mb4)) = LOWER(CONVERT('A''b' USING utf8mb4)) COLLATE utf8mb4_bin THEN 1 ELSE 0 END")]
    [TestCase(Platform.MariaDb, 11, "sequence", "SELECT CASE WHEN @@lower_case_table_names <> 0 AND LOWER(CONVERT('a''b' USING utf8mb4)) = LOWER(CONVERT('A''b' USING utf8mb4)) COLLATE utf8mb4_bin THEN 1 ELSE 0 END")]
    public void TheServerIsAskedInItsOwnTerms(Platform platform, int version, string kind, string expected)
    {
        var (command, asked) = Server(_ => 1);
        Assert.That(DuplicateDeclarations.AreOneName(command, platform, version, kind, "a'b", "A'b"), Is.True);
        Assert.That(asked, Is.EqualTo(new[] { expected }));
    }

    private static SqlScript Trigger(string file, string sql)
    {
        var script = new SqlScript { Name = file, FilePath = file };
        script.Batches.Add(sql);
        return script;
    }

    [TestCase(Platform.MariaDb, 1104, 0, "tr", false)]
    [TestCase(Platform.MariaDb, 1104, 1, "tr", true)]
    [TestCase(Platform.MariaDb, 1104, 2, "tr", true)]
    [TestCase(Platform.MariaDb, 1104, 1, "Tr", false)]
    [TestCase(Platform.MariaDb, 1104, 1, "other", false)]
    [TestCase(Platform.MySQL, 507, 1, "tr", false)]
    [TestCase(Platform.MySQL, 800, 0, "tr", true)]
    [TestCase(Platform.MySQL, 804, 0, "tr", true)]
    [TestCase(Platform.MySQL, 804, 0, "other", false)]
    public void TriggersThatDifferOnlyInCase_AreNamedWhereTheServerLosesOne(Platform platform, int version, int setting, string second, bool refused)
    {
        var (command, _) = Server(_ => setting);
        var scripts = new[] { Trigger("a.sql", "CREATE TRIGGER Tr BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1"), Trigger("b.sql", $"CREATE TRIGGER {second} BEFORE UPDATE ON t FOR EACH ROW SET NEW.a = 1") };

        Assert.That(DuplicateDeclarations.TriggersOneWillLose(command, platform, version, scripts, s => s.Name),
            Is.EqualTo(refused ? new[] { "trigger names 'Tr' (a.sql) and 'tr' (b.sql) differ only in case" } : Array.Empty<string>()));
    }

    [Test]
    public void ATriggerScriptThatCanCallItselfOff_IsNotPartOfAPair()
    {
        var (command, asked) = Server(_ => 1);
        var scripts = new[] { Trigger("a.sql", "CREATE TRIGGER Tr BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1"), Trigger("b.sql", "CREATE TRIGGER tr BEFORE UPDATE ON t FOR EACH ROW SET NEW.a = 1") };
        scripts[1].Batches.Insert(0, "CALL skip_unless('eu', 'SCHEMASMITH: SHOULD NOT APPLY')");

        Assert.That(DuplicateDeclarations.TriggersOneWillLose(command, Platform.MariaDb, 1104, scripts, s => s.Name), Is.Empty);
        Assert.That(asked, Is.Empty);
    }
}
