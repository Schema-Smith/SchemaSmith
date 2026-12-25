// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// One object declared twice, for every kind of object a package declares in JSON, in one package per question so that
/// the whole table costs a few deploys. Two declarations that both apply to the target and that the server reads as one
/// name are refused before anything changes, by a deploy, a preview and a drift check alike; two of which one applies,
/// and two the server keeps apart, deploy and then find nothing to do. The subclass lists its engine's kinds, and
/// <see cref="EveryKindThePackageFormatDeclaresIsInTheTable"/> fails when one is missing.
/// </summary>
public abstract class DuplicateDeclarationsSharedTests : ObjectScriptDeployFixture
{
    protected const string Prefix = "dupdecl";

    /// <summary>One of the two declarations: its name, its gate (null for none) and 0 or 1, which picks its content.</summary>
    protected sealed record Half(string Name, string Gate, int Content)
    {
        public JObject Json(params (string Name, JToken Value)[] properties)
        {
            var json = new JObject { ["Name"] = Name };
            foreach (var (name, value) in properties) json[name] = value;
            if (Gate != null) json["ShouldApplyExpression"] = Gate;
            return json;
        }
    }

    protected sealed record DeclaredFile(string Folder, string Name, JObject Json);

    /// <param name="Name">The kind as the refusal and the product's own list name it.</param>
    /// <param name="Gated">False for a kind whose declarations have no ShouldApplyExpression.</param>
    protected sealed record Kind(string Name, Func<Half[], DeclaredFile[]> Write, bool Gated = true);

    protected abstract IReadOnlyList<Kind> Kinds { get; }

    /// <summary>Kinds the package format declares and this table leaves out, each with a line on the roadmap.</summary>
    protected virtual IReadOnlyList<string> KnownGaps => [];

    /// <summary>The kinds whose names this server reads as one when they differ only in case, and only in an accent.</summary>
    protected abstract IReadOnlyCollection<string> OneNameWhateverTheCase { get; }
    protected abstract IReadOnlyCollection<string> OneNameWhateverTheAccent { get; }

    protected abstract void DropObjects();

    /// <summary>How many objects of these packages the database holds.</summary>
    protected abstract long ObjectCount();

    private const string Applies = "1 = 1";
    private const string DoesNotApply = "1 = 0";

    protected static string Id(Kind kind) => kind.Name.Replace(" ", "").Replace("-", "");
    protected static string Plain(Kind kind) => $"{Prefix}_{Id(kind)}_Nme";

    [SetUp]
    public void StartClean() => DropObjects();

    [OneTimeTearDown]
    public void LeaveNothing() => DropObjects();

    protected void Write(IEnumerable<Kind> kinds, Func<Kind, Half[]> halves, string scriptFolders = "")
    {
        var files = kinds.SelectMany(k => k.Write(halves(k))).GroupBy(f => (f.Folder, f.Name)).Select(g => g.First()).ToList();
        WritePackage(scriptFolders, files.Select(f => f.Folder).Append("First").Distinct().ToArray());
        foreach (var file in files) WriteFile(file.Folder, file.Name + ".json", file.Json.ToString());
    }

    private static Half[] Twice(string first, string second, string firstGate, string secondGate, bool identical = false) =>
        [new(first, firstGate, 0), new(second, secondGate, identical ? 0 : 1)];

    private static List<string> Refusals(IEnumerable<string> log) => log.Where(l => l != null && l.StartsWith("ERROR ", StringComparison.Ordinal)).ToList();

    private static void AssertEachIsNamed(IEnumerable<Kind> kinds, Func<Kind, string[]> names, IReadOnlyList<string> log)
    {
        var said = string.Join("\n", Refusals(log));
        Assert.Multiple(() =>
        {
            foreach (var kind in kinds)
                Assert.That(said.Split('\n', ';').Any(l => l.Contains($"{kind.Name} ") && names(kind).All(n => l.Contains($"{n}'"))), Is.True,
                    $"the refusal must name the {kind.Name} and its names {string.Join(", ", names(kind))}; it said: {(said.Length > 0 ? said : string.Join("\n", log))}");
        });
    }

    private static List<string> Changes(DeployResult deploy) =>
        deploy.Audit.Where(r => r.Action != "downgraded").Select(r => $"{r.ObjectType} {r.ObjectName} {r.Action}").ToList();

    private void AssertDeploysAndThenFindsNothing(string what)
    {
        Deploy();
        var again = Deploy();
        Assert.That(Changes(again), Is.Empty,
            $"{what}: a second deploy must find nothing to do");
    }

    [Test]
    public void EveryKindThePackageFormatDeclaresIsInTheTable() =>
        Assert.That(Kinds.Select(k => k.Name).Concat(KnownGaps), Is.EquivalentTo(PackageDeclarations.Kinds(Platform)),
            "a kind of object the package format declares must have a row here, or be named in KnownGaps");

    [Test]
    public void TwoIdenticalDeclarations_AreRefused_AndNothingIsCreated()
    {
        Write(Kinds, k => Twice(Plain(k), Plain(k), k.Gated ? Applies : null, k.Gated ? Applies : null, identical: true));

        var refused = Deploy(expectSuccess: false);

        AssertEachIsNamed(Kinds, k => [Plain(k)], refused.Log);
        Assert.That(ObjectCount(), Is.Zero, "a refused deploy must not create anything");
    }

    [Test]
    public void OneOfTwoGatedDeclarationsDeploys_AndMakingBothApplyIsRefused_WithTheDeployedObjectsAsTheyWere()
    {
        var kinds = Kinds.Where(k => k.Gated).ToList();
        void OneApplies() => Write(kinds, k => Twice(Plain(k), Plain(k), Applies, DoesNotApply));

        OneApplies();
        AssertDeploysAndThenFindsNothing("one of two applies");
        // The one that applies, on its own: every object must be there, and be that one.
        var deployed = ObjectCount();
        Write(kinds, k => [new(Plain(k), null, 0)]);
        Assert.That(Changes(Deploy()), Is.Empty, "the gated pair must have deployed exactly what its applying half declares");
        Assert.That(ObjectCount(), Is.EqualTo(deployed), "the applying half on its own must not add an object the gated pair left out");

        Write(kinds, k => Twice(Plain(k), Plain(k), Applies, Applies));
        var refused = Deploy(expectSuccess: false);
        AssertEachIsNamed(kinds, k => [Plain(k)], refused.Log);
        Assert.That(string.Join("\n", Refusals(refused.Log)), Does.Contain("ShouldApplyExpression is true here"), "a gate that let both through is part of the reason");
        foreach (var mode in new[] { "--WhatIf", "--Drift" })
        {
            // The helpers are there from the deploys above, and on the MySQL family a drift check cannot bring its own.
            var run = RunDrift(mode, new Dictionary<string, string> { ["KindleTheForge"] = "false" });
            Assert.That(run.ExitCode, Is.EqualTo(2), $"{mode} must refuse what the deploy refuses: {run.Describe()}");
            Assert.That(run.Refusal, Is.Null, $"{mode} must refuse the target, not the run");
            AssertEachIsNamed(kinds, k => [Plain(k)], run.Log);
        }

        OneApplies();
        Assert.That(Changes(Deploy()), Is.Empty,
            "the refusals must have left every object as the first deploy made it");
    }

    [Test]
    public void TwoGatesThatTheDeploysFirstScriptsMakeTrue_AreRefusedBeforeAnyDeclaredObjectChanges()
    {
        var gate = $"(SELECT COUNT(*) FROM {Prefix}_ready) = 0";
        var pair = new Func<Kind, Half[]>(k => Twice(Plain(k), Plain(k), gate, gate));
        var table = Kinds.Where(k => k.Name == "index").ToList();
        Write(table, pair, """{ "FolderPath": "First", "QuenchSlot": "Objects" }""");
        WriteFile("First", "ready.sql", $"CREATE TABLE {Prefix}_ready (id INT)");

        var refused = Deploy(expectSuccess: false);

        AssertEachIsNamed(table, k => [Plain(k)], refused.Log);
        Assert.That(string.Join("\n", Refusals(refused.Log)), Does.Contain("before any declared object was changed"));
        Assert.That(ObjectCount(), Is.EqualTo(1), "only the script's own table may be there");
    }

    [Test]
    public void NamesThatDifferOnlyInCase_AreRefusedWhereTheServerReadsThemAsOne_AndDeployElsewhere() =>
        AssertPairs(k => (Plain(k), Plain(k).Replace("Nme", "nme")), OneNameWhateverTheCase);

    [Test]
    public void NamesThatDifferOnlyInAnAccent_AreRefusedWhereTheServerReadsThemAsOne_AndDeployElsewhere() =>
        AssertPairs(k => (Plain(k), Plain(k).Replace("Nme", "Nmé")), OneNameWhateverTheAccent);

    protected void AssertPairs(Func<Kind, (string First, string Second)> names, IReadOnlyCollection<string> oneName)
    {
        Half[] Pair(Kind k) => Twice(names(k).First, names(k).Second, null, null);
        var refusedKinds = Kinds.Where(k => oneName.Contains(k.Name)).ToList();
        var apart = Kinds.Where(k => !oneName.Contains(k.Name)).ToList();
        if (refusedKinds.Count > 0)
        {
            Write(refusedKinds, Pair);
            var refused = Deploy(expectSuccess: false);
            AssertEachIsNamed(refusedKinds, k => [names(k).First, names(k).Second], refused.Log);
            Assert.That(ObjectCount(), Is.Zero, "a refused deploy must not create anything");
        }
        if (apart.Count == 0) return;
        Write(apart, Pair);
        AssertDeploysAndThenFindsNothing("two names the server keeps apart");
    }

    // The kinds every engine has.

    protected virtual string TableSchema => null;
    protected virtual string IntType => "INT";
    protected virtual string BigIntType => "BIGINT";

    protected JObject Column(string name, string type = null, bool nullable = true) => new() { ["Name"] = name, ["DataType"] = type ?? IntType, ["Nullable"] = nullable };

    protected virtual JObject PrimaryKey(string table) => new() { ["Name"] = $"PK_{table}", ["PrimaryKey"] = true, ["Unique"] = true, ["IndexColumns"] = "id" };

    protected DeclaredFile TableFile(string name, string property = null, IEnumerable<JObject> items = null, IEnumerable<JObject> moreColumns = null)
    {
        var table = new JObject { ["Name"] = name };
        if (TableSchema != null) table["Schema"] = TableSchema;
        table["Columns"] = new JArray(new[] { Column("id", nullable: false), Column("a"), Column("b") }.Concat(moreColumns ?? []));
        table["Indexes"] = new JArray(PrimaryKey(name));
        if (property != null)
            table[property] = new JArray((table[property] as JArray ?? []).Concat(items ?? []));
        return new DeclaredFile("Tables", name, table);
    }

    protected static string TableOf(string kind) => $"{Prefix}_t_{kind.Replace(" ", "").Replace("-", "")}";

    /// <summary>A kind declared in a list of its table's.</summary>
    protected Kind InTable(string kind, string property, Func<Half, JObject> json, Func<IEnumerable<JObject>> moreColumns = null, Func<DeclaredFile[]> more = null, JObject before = null) =>
        new(kind, halves =>
        [
            TableFile(TableOf(kind), property, (before == null ? [] : new[] { before }).Concat(halves.Select(json)), moreColumns?.Invoke()),
            .. more?.Invoke() ?? []
        ]);

    /// <summary>A kind declared in a file of its own.</summary>
    protected Kind InFiles(string kind, string folder, Func<Half, JObject> json) =>
        new(kind, halves => halves.Select((h, i) =>
        {
            var declared = json(h);
            if (TableSchema != null) declared["Schema"] = TableSchema;
            return new DeclaredFile(folder, $"{Prefix}_{i}_{kind.Replace(" ", "")}", declared);
        }).ToArray());

    protected IEnumerable<Kind> KindsOfEveryEngine()
    {
        yield return InFiles("table", "Tables", h => h.Json(("Columns", new JArray(Column("id", nullable: false), Column($"c{h.Content}")))));
        yield return InTable("column", "Columns", h => h.Json(("DataType", h.Content == 0 ? IntType : BigIntType), ("Nullable", true)));
        yield return InTable("index", "Indexes", h => h.Json(("IndexColumns", h.Content == 0 ? "a" : "b")));
        yield return InTable("foreign key", "ForeignKeys", h =>
        {
            var key = h.Json(("Columns", h.Content == 0 ? "a" : "b"), ("RelatedTable", $"{Prefix}_t_parent"), ("RelatedColumns", "id"));
            if (TableSchema != null) key["RelatedTableSchema"] = TableSchema;
            return key;
        }, more: () => [TableFile($"{Prefix}_t_parent")]);
        yield return InTable("check constraint", "CheckConstraints", h => h.Json(("Expression", h.Content == 0 ? "a > 0" : "b > 1")));
    }
}
