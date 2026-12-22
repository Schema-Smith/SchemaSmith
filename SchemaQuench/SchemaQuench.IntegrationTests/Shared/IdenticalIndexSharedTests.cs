// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// An index whose name changed and nothing else is renamed. With two alike, the deploy paired one index with two names or
/// two indexes with one, and stopped on the second rename.
/// </summary>
[NonParallelizable]
public abstract class IdenticalIndexSharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "IdenticalIndexProduct";

    private bool IsSqlServer => Platform.GetBasePlatform() == Platform.SqlServer;
    private bool IsPostgreSql => Platform.GetBasePlatform() == Platform.PostgreSQL;
    private string SchemaName => IsSqlServer ? "dbo" : IsPostgreSql ? "public" : MainDb;

    private static readonly string[] Tables = ["ident_ix_one", "ident_ix_two"];

    [SetUp]
    [TearDown]
    public void DropTheTables()
    {
        foreach (var table in Tables) Exec($"DROP TABLE IF EXISTS {SchemaName}.{table}");
    }

    private void Write(bool indexOnly, params (string Table, string[] Indexes)[] tables)
    {
        WritePackageWith(indexOnly ? ", \"IndexOnlyTableQuenches\": true" : "", "");
        foreach (var (table, indexes) in tables)
            WriteFile("Tables", $"{table}.json", $$"""
                { {{(IsSqlServer || IsPostgreSql ? $"\"Schema\": \"{SchemaName}\", " : "")}}"Name": "{{table}}",
                  "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": true } ],
                  "Indexes": [ {{string.Join(", ", indexes.Select(i => $"{{ \"Name\": \"{i}\", \"IndexColumns\": \"a\" }}"))}} ] }
                """);
    }

    private string IndexesOn(string table)
    {
        var sql = IsSqlServer ? $"SELECT name FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.{table}') AND name IS NOT NULL"
            : IsPostgreSql ? $"SELECT indexname FROM pg_indexes WHERE schemaname = 'public' AND tablename = '{table}'"
            : $"SELECT DISTINCT INDEX_NAME FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}'";
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetValue(0).ToString());
        return string.Join(" ", names.Order(System.StringComparer.Ordinal));
    }

    private static string[] IndexActions(DeployResult result) =>
        result.Audit.Where(a => a.ObjectType == "index").Select(a => a.Action).Order(System.StringComparer.Ordinal).ToArray();

    protected void Converges(string from, string to, bool indexOnly, string[] actions, IReadOnlyDictionary<string, string> settings = null)
    {
        Write(false, (Tables[0], from.Split(' ')));
        Deploy(settings: settings);

        Write(indexOnly, (Tables[0], to.Split(' ')));
        var preview = Deploy(whatIf: true, settings: settings);
        Assert.That(IndexesOn(Tables[0]), Is.EqualTo(from), "precondition: the preview changed nothing");
        var deploy = Deploy(settings: settings);
        var again = Deploy(settings: settings);

        Assert.Multiple(() =>
        {
            Assert.That(IndexesOn(Tables[0]), Is.EqualTo(to));
            Assert.That(IndexActions(deploy), Is.EqualTo(actions), "one rename for each index that has a new name to take");
            Assert.That(IndexActions(preview), Has.Length.EqualTo(actions.Length), $"the preview lists what the deploy does: {string.Join(", ", IndexActions(preview))}");
            Assert.That(IndexActions(again), Is.Empty, "a redeploy changes nothing");
        });
    }

    private static readonly object[] Changes =
    [
        new object[] { "ix_ident_a ix_ident_b", "ix_ident_a", new[] { "dropped" } },
        new object[] { "ix_ident_a ix_ident_b", "ix_ident_c", new[] { "dropped", "renamed" } },
        new object[] { "ix_ident_a", "ix_ident_c ix_ident_d", new[] { "created", "renamed" } },
        new object[] { "ix_ident_a ix_ident_b", "ix_ident_c ix_ident_d", new[] { "renamed", "renamed" } }
    ];

    [TestCaseSource(nameof(Changes))]
    public void IdenticalIndexes_AreEachRenamedOnce(string from, string to, string[] actions) => Converges(from, to, false, actions);

    [TestCaseSource(nameof(Changes))]
    public void IdenticalIndexes_AreEachRenamedOnce_OnAnIndexOnlyDeploy(string from, string to, string[] actions) => Converges(from, to, true, actions);

    // An index name is shared by two tables on every engine but PostgreSQL, and each is its own index.
    [TestCase(false)]
    [TestCase(true)]
    public void IndexesOfOneNameOnTwoTables_AreBothRenamed(bool indexOnly)
    {
        if (IsPostgreSql) Assert.Ignore("A PostgreSQL index name is unique in its schema.");
        Write(false, (Tables[0], ["ix_ident_a"]), (Tables[1], ["ix_ident_a"]));
        Deploy();

        Write(indexOnly, (Tables[0], ["ix_ident_c"]), (Tables[1], ["ix_ident_d"]));
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(IndexesOn(Tables[0]), Is.EqualTo("ix_ident_c"));
            Assert.That(IndexesOn(Tables[1]), Is.EqualTo("ix_ident_d"));
            Assert.That(IndexActions(deploy), Is.EqualTo(new[] { "renamed", "renamed" }), "neither is rebuilt");
        });
    }
}
