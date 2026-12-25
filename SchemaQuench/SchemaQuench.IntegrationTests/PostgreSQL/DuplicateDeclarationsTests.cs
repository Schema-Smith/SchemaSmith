// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class DuplicateDeclarationsTests : DuplicateDeclarationsSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "DuplicateDeclarationsProduct";
    protected override string TableSchema => "public";
    protected override string IntType => "integer";
    protected override string BigIntType => "bigint";

    // Every name is created quoted, so no two spellings are one name.
    protected override IReadOnlyCollection<string> OneNameWhateverTheCase => [];
    protected override IReadOnlyCollection<string> OneNameWhateverTheAccent => [];

    protected override IReadOnlyList<Kind> Kinds =>
    [
        .. KindsOfEveryEngine(),
        InTable("statistic", "Statistics", h => h.Json(("Kind", h.Content == 0 ? "ndistinct" : "dependencies"), ("StatisticsColumns", "a, b"))),
        InTable("exclude constraint", "ExcludeConstraints", h => h.Json(("AccessMethod", "btree"),
            ("ExcludeColumns", new JArray(new JObject { ["Column"] = h.Content == 0 ? "a" : "b", ["Operator"] = "=" })))),
        InTable("policy", "Policies", h => h.Json(("Command", h.Content == 0 ? "SELECT" : "DELETE"), ("UsingExpression", "a > 0"))),
        InFiles("enum type", "Enum Types", h => h.Json(("Values", h.Content == 0 ? new JArray("x") : new JArray("x", "y")))),
        InFiles("domain type", "Domain Types", h => h.Json(("DataType", "integer"), ("NotNull", h.Content == 1))),
        new("domain check constraint", halves =>
        [
            new DeclaredFile("Domain Types", $"{Prefix}_owner_domain", new JObject
            {
                ["Schema"] = "public", ["Name"] = $"{Prefix}_owner_domain", ["DataType"] = "integer",
                ["CheckConstraints"] = new JArray(halves.Select(h => h.Json(("Expression", $"VALUE > {h.Content}"))))
            })
        ], Gated: false),
        InFiles("materialized view", "Materialized Views", h => h.Json(("Definition", $"SELECT {h.Content} AS v{h.Content}"))),
        new("materialized view index", halves =>
        [
            new DeclaredFile("Materialized Views", $"{Prefix}_owner_view", new JObject
            {
                ["Schema"] = "public", ["Name"] = $"{Prefix}_owner_view", ["Definition"] = "SELECT 1 AS a, 2 AS b",
                ["Indexes"] = new JArray(halves.Select(h => h.Json(("IndexColumns", h.Content == 0 ? "a" : "b"))))
            })
        ]),
        InFiles("sequence", "Sequences", h => h.Json(("Increment", h.Content + 1)))
    ];

    // The deploy names a column's CheckExpression CK_<table>_<column>. Converging both changed the check at every deploy.
    [Test]
    public void AColumnsCheckExpression_AndATableCheckUnderTheNameItGets_AreRefused()
    {
        var column = Column("x", "integer");
        column["CheckExpression"] = "x > 0";
        var kind = new Kind("check constraint", halves => [TableFile($"{Prefix}_t", "CheckConstraints", halves.Select(h => h.Json(("Expression", "x > 5"))), [column])]);
        Write([kind], _ => [new($"CK_{Prefix}_t_x", null, 0)]);

        var refused = string.Join("\n", Deploy(expectSuccess: false).Log);

        Assert.That(refused, Does.Contain($"check constraint 'CK_{Prefix}_t_x'").And.Contain("CheckExpression of column 'x'"));
        Assert.That(ObjectCount(), Is.Zero, "a refused deploy must not create anything");
    }

    protected override long ObjectCount() => Count($"""
        SELECT (SELECT COUNT(*) FROM pg_class WHERE relname LIKE '{Prefix}%') + (SELECT COUNT(*) FROM pg_type WHERE typname LIKE '{Prefix}%' AND typtype IN ('e', 'd'))
        """);

    protected override void DropObjects() => Exec($"""
        DO $$ DECLARE r record; BEGIN
          FOR r IN SELECT oid::regclass AS n FROM pg_class WHERE relname LIKE '{Prefix}%' AND relkind = 'm' LOOP EXECUTE 'DROP MATERIALIZED VIEW ' || r.n || ' CASCADE'; END LOOP;
          FOR r IN SELECT oid::regclass AS n FROM pg_class WHERE relname LIKE '{Prefix}%' AND relkind = 'r' LOOP EXECUTE 'DROP TABLE ' || r.n || ' CASCADE'; END LOOP;
          FOR r IN SELECT oid::regclass AS n FROM pg_class WHERE relname LIKE '{Prefix}%' AND relkind = 'S' LOOP EXECUTE 'DROP SEQUENCE ' || r.n || ' CASCADE'; END LOOP;
          FOR r IN SELECT oid::regtype AS n FROM pg_type WHERE typname LIKE '{Prefix}%' AND typtype IN ('e', 'd') LOOP EXECUTE 'DROP TYPE ' || r.n || ' CASCADE'; END LOOP;
        END $$
        """);
}
