// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[TestFixture]
public class RebuiltTableKeysTests : RebuiltTableKeysMySqlFamilySharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ConstraintColumns => Server >= new Version(8, 0) ? "tag DESC" : "tag";
    protected override bool HasChecks => Server >= new Version(8, 0, 16);
    // A MySQL column has no check of its own.
    protected override string PriceCheck => "";
    protected override string CheckConstraints => HasChecks ? """{ "Name": "ck_rbk_qty", "Expression": "qty > 0" }, { "Name": "ck_rbk_price", "Expression": "price > 0" }""" : "";
    protected override string Checks => $"""
        SELECT GROUP_CONCAT(CONCAT(c.CONSTRAINT_NAME, ' ', c.CHECK_CLAUSE, t.ENFORCED) ORDER BY c.CONSTRAINT_NAME SEPARATOR '; ')
          FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS c JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS t ON t.CONSTRAINT_SCHEMA = c.CONSTRAINT_SCHEMA AND t.CONSTRAINT_NAME = c.CONSTRAINT_NAME
         WHERE t.TABLE_SCHEMA = DATABASE() AND t.TABLE_NAME = '{Table}' AND t.CONSTRAINT_TYPE = 'CHECK'
        """;

    [Test]
    public void AKeyOverAnExpression_IsThereWhileTheDeployStillRuns()
    {
        if (Server < new Version(8, 0, 13)) Assert.Ignore("The server has no index over an expression.");
        const string indexes = """{ "Name": "ux_rbk_lower", "Unique": true, "IndexColumns": "(concat(lower(`code`),_utf8mb4'é\\'x'))" }""";
        FirstDeploy();
        Declare(Int, indexes);
        Deploy();
        var before = Rules();
        WriteFile("Between", "rows.sql", TryEach(("expression", Insert(11, "'A'", "91"))));
        Declare("bigint", indexes);

        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(deploy.DescribeAudit(), Does.Contain("rebuilt"));
            Assert.That(WentIn(), Is.Empty);
            Assert.That(Rules(), Is.EqualTo(before));
        });
    }

    [Test]
    public void ACheckThatIsNotEnforced_ComesBackSo()
    {
        if (!HasChecks) Assert.Ignore("The server has no check constraints.");
        FirstDeploy();
        Exec($"ALTER TABLE {Table} ALTER CHECK ck_rbk_qty NOT ENFORCED; UPDATE {Table} SET qty = -5 WHERE id = 1");
        var before = Rules();
        Declare("bigint");

        var deploy = Deploy();

        Assert.That(Rules(), Is.EqualTo(before), string.Join("\n", deploy.Log));
    }
}
