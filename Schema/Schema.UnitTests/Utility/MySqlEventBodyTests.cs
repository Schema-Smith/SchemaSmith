// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Reflection;
using MySqlConnector;
using NSubstitute;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

/// <summary>An event's body is read from SHOW CREATE EVENT: INFORMATION_SCHEMA shows its string literals already unescaped.</summary>
public class MySqlEventBodyTests
{
    // The shape SHOW CREATE EVENT prints on MySQL 8.0.46 and MariaDB 11.4.13; both double a quote in the comment.
    private const string Plain = @"CREATE DEFINER=`TestUser`@`%` EVENT `e` ON SCHEDULE EVERY 1 DAY STARTS '2037-01-01 00:00:00' ON COMPLETION NOT PRESERVE DISABLE DO ";

    [TestCase(Plain, @"INSERT INTO t VALUES ('C:\\new', 'it''s', 'q\'q', ""say """"hi"""""")")]
    [TestCase(Plain, "BEGIN\n  -- it's \\ a DO\n  SELECT 'a\\\\b';\nEND")]
    [TestCase(Plain, "INSERT INTO t VALUES (' DO \\\\ ')")]
    [TestCase(@"CREATE DEFINER=`TestUser`@`%` EVENT `do ``it` ON SCHEDULE AT '2037-01-01 00:00:00' ON COMPLETION PRESERVE DISABLE COMMENT ' DO x' DO ", "SELECT 1")]
    [TestCase(@"CREATE DEFINER=`TestUser`@`%` EVENT `e` ON SCHEDULE EVERY '1:30' HOUR_MINUTE ON COMPLETION NOT PRESERVE DISABLE COMMENT 'it''s a \\ ""q"" é\nline2 DO \\' DO ", "SELECT 1")]
    [TestCase(@"CREATE EVENT `e` ON SCHEDULE EVERY 1 DAY ON COMPLETION NOT PRESERVE DISABLE COMMENT 'a \' DO b' DO ", "SELECT 1")]
    [TestCase("CREATE DEFINER=\"TestUser\"@\"%\" EVENT \"a DO \"\" b\" ON SCHEDULE EVERY 1 DAY ON COMPLETION NOT PRESERVE ENABLE DO ", "SELECT 1")]
    [TestCase("CREATE DEFINER=TestUser@`%` EVENT do_é ON SCHEDULE EVERY 1 DAY ON COMPLETION NOT PRESERVE ENABLE DO ", "SELECT 1")]
    public void TheBodyIsEverythingAfterTheStatementsOwnDo(string head, string body)
    {
        Assert.That(MySqlEventBody.From(head + body), Is.EqualTo(body));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("CREATE EVENT `DO` ON SCHEDULE EVERY 1 DAY COMMENT 'DO x'")]
    public void WithoutADoThereIsNoBody(string shown)
    {
        Assert.That(MySqlEventBody.From(shown), Is.Null);
    }

    [Test]
    public void AnAccountWithoutTheEventPrivilege_IsToldWhatToGrant()
    {
        var server = new FakeServer { Refuses = Error(1044, "Access denied for user 'u'@'%' to database 'shop'") };

        var ex = Assert.Throws<RunFailedException>(() => MySqlEventBody.Read(server.Command, "shop", "nightly"));

        Assert.That(ex!.Message, Does.Contain("event `nightly`").And.Contains("Grant this account EVENT on shop"));
    }

    [Test]
    public void AnEventThatIsNotThere_HasNoBody()
    {
        var server = new FakeServer { Refuses = Error(1539, "Unknown event 'nightly'") };

        Assert.That(MySqlEventBody.Read(server.Command, "shop", "nightly"), Is.Null);
    }

    [Test]
    public void ABodyTheServerDoesNotShow_IsRefusedByName()
    {
        var server = new FakeServer { Shown = "" };

        var ex = Assert.Throws<RunFailedException>(() => MySqlEventBody.Read(server.Command, "shop", "nightly"));

        Assert.That(ex!.Message, Does.Contain("`nightly`"));
    }

    [Test]
    public void TheLiveBodyIsRecordedAsItWasWritten_AndTheDeclarationIsLeftAlone()
    {
        var server = new FakeServer { Shown = Plain + @"SELECT 'C:\\new'", Catalog = @"SELECT 'C:\new'" };
        var json = Declared(@"SELECT 'C:\\\\other'");
        var warnings = new List<string>();

        var deployed = MySqlEventBody.Capture(server.Command, "shop", json, _ => true, warnings.Add);

        Assert.Multiple(() =>
        {
            Assert.That(deployed, Is.EqualTo(json));
            Assert.That(warnings, Is.Empty);
            Assert.That(server.Executed.Single(), Does.Contain(@"('nightly', 'SELECT ''C:\\\\new''')"));
        });
    }

    // What 2026.12.0 extracted matched the catalog's text and was left alone. Replacing the event with it would turn C:\new
    // into C: and a line feed.
    [Test]
    public void ADeclarationHoldingTheCatalogsText_KeepsTheServersBody_AndSaysSo()
    {
        var server = new FakeServer { Shown = Plain + @"SELECT 'C:\\new'", Catalog = @"SELECT 'C:\new'" };
        var warnings = new List<string>();

        var deployed = MySqlEventBody.Capture(server.Command, "shop", Declared(@"SELECT 'C:\\new'"), _ => true, warnings.Add);

        Assert.Multiple(() =>
        {
            Assert.That((string)JsonText.ParseArray(deployed)[0]["Definition"], Is.EqualTo(@"SELECT 'C:\\new'"));
            Assert.That((string)JsonText.ParseArray(deployed)[0]["Starts"], Is.EqualTo("2037-01-01T00:00:00"), "the rest is untouched");
            Assert.That(warnings.Single(), Does.Contain("`nightly`").And.Contains("Extract the event again"));
        });
    }

    [TestCase(@"SELECT 'C:\\\\new';")]
    [TestCase(@"\n  SELECT 'C:\\\\new';\r\n")]
    public void WhatTheServerDropsAtTheEndsOfABody_IsNotAChange(string definitionJson)
    {
        var server = new FakeServer { Shown = Plain + @"SELECT 'C:\\new'", Catalog = @"SELECT 'C:\new'" };
        var warnings = new List<string>();

        var deployed = MySqlEventBody.Capture(server.Command, "shop", Declared(definitionJson), _ => true, warnings.Add);

        Assert.Multiple(() =>
        {
            Assert.That((string)JsonText.ParseArray(deployed)[0]["Definition"], Is.EqualTo(@"SELECT 'C:\\new'"));
            Assert.That(warnings, Is.Empty);
        });
    }

    [Test]
    public void AnEventItsGateLeavesOut_IsNotRead()
    {
        var server = new FakeServer { Refuses = Error(1044, "Access denied") };
        var json = """[{"Name":"nightly","Definition":"SELECT 1","ShouldApplyExpression":"1 = 0"}]""";

        Assert.That(MySqlEventBody.Capture(server.Command, "shop", json, _ => false, _ => { }), Is.EqualTo(json));
    }

    private static string Declared(string definitionJson) =>
        $$"""[{"Name":"nightly","Definition":"{{definitionJson}}","Starts":"2037-01-01T00:00:00"}]""";

    private static MySqlException Error(int number, string message) =>
        (MySqlException)Activator.CreateInstance(typeof(MySqlException), BindingFlags.Instance | BindingFlags.NonPublic, null,
            [(MySqlErrorCode)number, message], null)!;

    private sealed class FakeServer
    {
        public string Shown { get; init; }
        public string Catalog { get; init; }
        public MySqlException Refuses { get; init; }
        public List<string> Executed { get; } = [];
        public IDbCommand Command { get; } = Substitute.For<IDbCommand>();

        public FakeServer()
        {
            Command.ExecuteReader().Returns(_ =>
            {
                Assert.That(Command.CommandText, Is.EqualTo("SHOW CREATE EVENT `shop`.`nightly`"));
                if (Refuses != null) throw Refuses;
                var reader = Substitute.For<IDataReader>();
                reader.Read().Returns(true, false);
                reader.GetOrdinal("Create Event").Returns(3);
                reader.GetString(3).Returns(Shown);
                return reader;
            });
            Command.ExecuteScalar().Returns(_ => Command.CommandText.Contains("EVENT_DEFINITION") ? Catalog : null);
            Command.ExecuteNonQuery().Returns(_ =>
            {
                Executed.Add(Command.CommandText);
                return 0;
            });
        }
    }
}
