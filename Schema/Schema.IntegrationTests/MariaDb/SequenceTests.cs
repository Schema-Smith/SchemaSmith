// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.MariaDb;

/// <summary>
/// Declared MariaDB sequences converge through SchemaSmith_SequenceQuench: created with their attributes, altered
/// in place when an attribute changes, left alone when nothing changed, never moved from their current value.
/// Each test owns a uniquely named sequence on the suite's main database.
/// </summary>
[Category("MariaDb")]
[TestFixture]
[Category("Integration")]
public class SequenceTests
{
    private IDbConnection _connection;
    private string _db = "";
    private int _versionNum;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _db = FixtureSetup.MainDb;
        _connection = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        _connection.Open();
        _versionNum = Convert.ToInt32(Scalar("SELECT SchemaSmith_ServerVersionNum()"));
    }

    [SetUp]
    public void SetUp()
    {
        if (_versionNum < 1003 && TestContext.CurrentContext.Test.MethodName != nameof(BelowMariaDb103_ADeclaredSequence_IsSkipped_AndRecordedAsDowngraded))
            Assert.Ignore("Sequences arrived in MariaDB 10.3.");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _connection?.Close();
        _connection?.Dispose();
    }

    private static string Uid() => Guid.NewGuid().ToString("N")[..8];

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private object Scalar(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        return cmd.ExecuteScalar();
    }

    private long Long(string sql) => Convert.ToInt64(Scalar(sql));

    private void Deploy(string json, bool whatIf = false) =>
        Exec($"CALL SchemaSmith_SequenceQuench('{_db}', '{json.Replace("'", "''")}', {(whatIf ? 1 : 0)})");

    private string Attributes(string name) =>
        Scalar($"SELECT CONCAT(start_value, '|', increment, '|', minimum_value, '|', maximum_value, '|', cache_size, '|', cycle_option) FROM `{name}`")?.ToString();

    private long Audits(string name, string action) =>
        Long($"SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectName = '{name}' AND ActionType = '{action}'");

    private bool Exists(string name) =>
        Long($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{_db}' AND TABLE_NAME = '{name}' AND TABLE_TYPE = 'SEQUENCE'") == 1;

    [Test]
    public void BelowMariaDb103_ADeclaredSequence_IsSkipped_AndRecordedAsDowngraded()
    {
        if (_versionNum >= 1003) Assert.Ignore("Covers the servers without sequences, below MariaDB 10.3.");
        var name = "seq_" + Uid();

        Deploy($"[{{\"Name\": \"{name}\"}}]");

        Assert.Multiple(() =>
        {
            Assert.That(Exists(name), Is.False);
            Assert.That(Audits(name, "downgraded"), Is.EqualTo(1), "the run's manifest and exit code come from this row");
        });
    }

    [Test]
    public void ADeclaredSequence_IsCreatedWithItsAttributes()
    {
        var name = "seq_attrs_" + Uid();
        try
        {
            Deploy($$"""[{ "Name": "{{name}}", "Start": 100, "Increment": 5, "MinValue": 10, "MaxValue": 10000, "Cache": 20, "Cycle": true }]""");
            Assert.Multiple(() =>
            {
                Assert.That(Exists(name), Is.True, "the sequence must be created");
                Assert.That(Attributes(name), Is.EqualTo("100|5|10|10000|20|1"), "every declared attribute must be on the sequence");
                Assert.That(Long($"SELECT NEXTVAL(`{name}`)"), Is.EqualTo(100), "it starts where it was declared to");
                Assert.That(Audits(name, "created"), Is.EqualTo(1), "the manifest records the creation");
            });
        }
        finally
        {
            Exec($"DROP SEQUENCE IF EXISTS `{name}`");
        }
    }

    [Test]
    public void ChangedAttributes_Converge_AndTheCurrentValueIsNeverReset()
    {
        var name = "seq_conv_" + Uid();
        try
        {
            Deploy($$"""[{ "Name": "{{name}}", "Start": 1, "Increment": 1 }]""");
            Long($"SELECT NEXTVAL(`{name}`)");
            Long($"SELECT NEXTVAL(`{name}`)");

            // The new bound stays above the values the first cache reserved: MariaDB itself cycles a sequence whose cached
            // position has passed a lowered MaxValue, which is the engine's rule and not a reset.
            Deploy($$"""[{ "Name": "{{name}}", "Start": 50, "Increment": 2, "MaxValue": 500000, "Cache": 10, "Cycle": true }]""");

            Assert.Multiple(() =>
            {
                Assert.That(Attributes(name), Is.EqualTo("50|2|1|500000|10|1"), "each changed attribute is altered in place; MinValue was left out, so the engine's stays");
                Assert.That(Long($"SELECT NEXTVAL(`{name}`)"), Is.GreaterThan(2), "converging attributes must not move the sequence back: the numbers it handed out are in use");
                Assert.That(Audits(name, "modified"), Is.EqualTo(1), "the manifest records one alteration");
            });
        }
        finally
        {
            Exec($"DROP SEQUENCE IF EXISTS `{name}`");
        }
    }

    [Test]
    public void RedeployingAnUnchangedSequence_DoesNothing()
    {
        var name = "seq_same_" + Uid();
        try
        {
            var json = $$"""[{ "Name": "{{name}}", "Start": 7, "Increment": 3, "MinValue": 1, "MaxValue": 9000, "Cache": 1000, "Cycle": false }]""";
            Deploy(json);
            var before = Attributes(name);
            Deploy(json);
            Assert.Multiple(() =>
            {
                Assert.That(Attributes(name), Is.EqualTo(before));
                Assert.That(Audits(name, "modified"), Is.Zero, "an unchanged sequence must not be altered");
                Assert.That(Audits(name, "created"), Is.EqualTo(1));
            });
        }
        finally
        {
            Exec($"DROP SEQUENCE IF EXISTS `{name}`");
        }
    }

    private string Comment(string name) =>
        Scalar($"SELECT TABLE_COMMENT FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{_db}' AND TABLE_NAME = '{name}'")?.ToString();

    // G7: a sequence's Description is its COMMENT, as on PostgreSQL: set at creation, converged after, left alone when
    // omitted and removed by "".
    [Test]
    public void ADeclaredDescription_IsSetConvergedAndRemoved_AndAnOmittedOneIsLeftAlone()
    {
        var name = "seq_desc_" + Uid();
        try
        {
            Deploy($$"""[{ "Name": "{{name}}", "Description": "Order numbers" }]""");
            Assert.That(Comment(name), Is.EqualTo("Order numbers"), "created with its comment");

            Deploy($$"""[{ "Name": "{{name}}", "Description": "The customer's order numbers" }]""", whatIf: true);
            Assert.Multiple(() =>
            {
                Assert.That(Comment(name), Is.EqualTo("Order numbers"), "WhatIf changes nothing");
                Assert.That(Audits(name, "wouldModify"), Is.EqualTo(1), "the preview reports the change");
            });

            Deploy($$"""[{ "Name": "{{name}}", "Description": "The customer's order numbers" }]""");
            Assert.That(Comment(name), Is.EqualTo("The customer's order numbers"), "a changed description converges");

            Deploy($$"""[{ "Name": "{{name}}" }]""");
            Assert.That(Comment(name), Is.EqualTo("The customer's order numbers"), "an omitted description leaves the comment alone");

            Deploy($$"""[{ "Name": "{{name}}", "Description": "" }]""");
            Assert.Multiple(() =>
            {
                Assert.That(Comment(name), Is.Empty, "\"\" removes it");
                Assert.That(Audits(name, "modified"), Is.EqualTo(2), "one alteration per changed deploy, none for the omitted one");
            });
        }
        finally
        {
            Exec($"DROP SEQUENCE IF EXISTS `{name}`");
        }
    }

    // The server holds these as two sequences; the first was taken for the second, which then failed the deploy.
    [TestCase("_Pair", "_pair")]
    [TestCase("_resume", "_r\u00e9sum\u00e9")]
    public void TwoSequencesTheServerTellsApart_EachConvergeOnTheirOwn(string firstEnd, string secondEnd)
    {
        if (firstEnd == "_Pair" && Long("SELECT @@lower_case_table_names") != 0) Assert.Ignore("This server reads the two names as one.");
        string first = "seq" + Uid() + firstEnd, second = first[..11] + secondEnd;
        string Declared(int firstIncrement, int secondIncrement) =>
            $$"""[{ "Name": "{{first}}", "DataType": "int", "Increment": {{firstIncrement}} }, { "Name": "{{second}}", "DataType": "int", "Increment": {{secondIncrement}} }]""";
        try
        {
            Deploy(Declared(2, 3));
            Deploy(Declared(2, 5));
            Assert.Multiple(() =>
            {
                Assert.That(Long($"SELECT increment FROM `{first}`"), Is.EqualTo(2));
                Assert.That(Long($"SELECT increment FROM `{second}`"), Is.EqualTo(5));
                Assert.That(Long("SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ActionType = 'modified'"
                                 + $" AND CAST(ObjectName AS BINARY) IN (CAST('{first}' AS BINARY), CAST('{second}' AS BINARY))"), Is.EqualTo(1), "only the second changed");
            });
        }
        finally
        {
            Exec($"DROP SEQUENCE IF EXISTS `{first}`");
            Exec($"DROP SEQUENCE IF EXISTS `{second}`");
        }
    }

    // An earlier read of the database took the sequence for a held table the deploy cannot act on.
    [Test]
    public void ADeclaredSequence_IsFound_ThoughItsNameIsAmongTheHeldTablesLeftOut()
    {
        if (_versionNum < 1003) Assert.Ignore("MariaDB has no sequences below 10.3.");
        var name = "seq_left_out_" + Uid();
        try
        {
            Exec($"CREATE SEQUENCE `{name}`");
            Exec($"SET @ss_skip_scope_db = '{_db}', @ss_exempt_held = 'other_a,{name},other_b'");

            Deploy($$"""[{ "Name": "{{name}}", "Increment": 2 }]""");

            Assert.That(Attributes(name), Does.Contain("|2|"));
            Assert.That(Scalar("SELECT CONVERT(@ss_exempt_held USING utf8mb4)"), Is.EqualTo("other_a,other_b"));
        }
        finally
        {
            Exec("SET @ss_skip_scope_db = NULL, @ss_exempt_held = NULL");
            Exec($"DROP SEQUENCE IF EXISTS `{name}`");
        }
    }

    // The last one won, exit code 0, and every later deploy altered the sequence twice.
    [TestCase(false)]
    [TestCase(true)]
    public void OneSequenceDeclaredTwice_IsRefusedByName_BeforeAnythingChanges(bool whatIf)
    {
        if (_versionNum < 1003) Assert.Ignore("MariaDB has no sequences below 10.3.");
        string other = "seq_other_" + Uid(), name = "seq_twice_" + Uid();
        try
        {
            var e = Assert.Throws<MySqlConnector.MySqlException>(() => Deploy($$"""[{ "Name": "{{other}}" }, { "Name": "{{name}}" }, { "Name": "`{{name}}`", "Increment": 2 }]""", whatIf));
            Assert.Multiple(() =>
            {
                Assert.That(e!.Message, Does.Contain($"sequence {name}").And.Contain("ShouldApplyExpression"));
                Assert.That(Exists(other), Is.False, "nothing was created");
            });

            Deploy($$"""[{ "Name": "{{name}}", "ShouldApplyExpression": "1 = 0" }, { "Name": "{{name}}", "Increment": 2, "ShouldApplyExpression": "1 = 1" }]""");
            Assert.That(Attributes(name), Does.Contain("|2|"), "one that applies is no clash");
        }
        finally
        {
            Exec($"DROP SEQUENCE IF EXISTS `{other}`");
            Exec($"DROP SEQUENCE IF EXISTS `{name}`");
        }
    }

    [Test]
    public void WhatIf_ReportsAndChangesNothing()
    {
        var name = "seq_whatif_" + Uid();
        try
        {
            Deploy($$"""[{ "Name": "{{name}}", "Start": 1 }]""", whatIf: true);
            Assert.Multiple(() =>
            {
                Assert.That(Exists(name), Is.False, "WhatIf creates nothing");
                Assert.That(Audits(name, "wouldCreate"), Is.EqualTo(1), "the preview says what the real run would create");
            });
            Deploy($$"""[{ "Name": "{{name}}", "Start": 1 }]""");
            Deploy($$"""[{ "Name": "{{name}}", "Start": 1, "Increment": 9 }]""", whatIf: true);
            Assert.Multiple(() =>
            {
                Assert.That(Attributes(name), Does.StartWith("1|1|"), "WhatIf alters nothing");
                Assert.That(Audits(name, "wouldModify"), Is.EqualTo(1), "the preview says what the real run would alter");
            });
        }
        finally
        {
            Exec($"DROP SEQUENCE IF EXISTS `{name}`");
        }
    }

    [Test]
    public void ADeclaredDataType_IsAppliedFrom115_AndADowngradeBelowIt()
    {
        var name = "seq_type_" + Uid();
        try
        {
            Deploy($$"""[{ "Name": "{{name}}", "DataType": "int", "Start": 1 }]""");
            Assert.That(Exists(name), Is.True, "the sequence is created either way");
            if (_versionNum >= 1105)
            {
                Assert.That(Scalar($"SELECT LOWER(DATA_TYPE) FROM INFORMATION_SCHEMA.SEQUENCES WHERE SEQUENCE_SCHEMA = '{_db}' AND SEQUENCE_NAME = '{name}'")?.ToString(), Is.EqualTo("int"),
                    "from 11.5 the declared type is the sequence's type");
                Assert.That(Audits(name, "downgraded"), Is.Zero);
            }
            else
            {
                Assert.That(Audits(name, "downgraded"), Is.EqualTo(1), "below 11.5 the type cannot be set, and the manifest says so");
            }
        }
        finally
        {
            Exec($"DROP SEQUENCE IF EXISTS `{name}`");
        }
    }
}
