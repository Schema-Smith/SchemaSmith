// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Text.RegularExpressions;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.SqlServer;

/// <summary>
/// <c>SchemaSmith.fn_QuoteNameIfNeeded</c> writes an extracted alias type's name parts (#811): bare when DDL takes the part
/// bare, so an ordinary name reads as it always has, and bracketed otherwise, so the column can be created from the file.
/// The engine is the oracle for the second half: each result must parse as one name.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class QuoteNameIfNeededTests
{
    private static string Quote(IDbCommand cmd, string name)
    {
        cmd.CommandText = "SELECT SchemaSmith.fn_QuoteNameIfNeeded(@n)";
        cmd.Parameters.Clear();
        var p = cmd.CreateParameter();
        p.ParameterName = "@n";
        p.Value = name;
        cmd.Parameters.Add(p);
        var result = cmd.ExecuteScalar()?.ToString();
        cmd.Parameters.Clear();
        return result;
    }

    [TestCase("Code", "Code")]
    [TestCase("_x9", "_x9")]
    [TestCase("a@b$c#d", "a@b$c#d")]
    [TestCase("My Code", "[My Code]")]
    [TestCase("Code (eu)", "[Code (eu)]")]
    [TestCase("a.b", "[a.b]")]
    [TestCase("a]b", "[a]]b]")]
    [TestCase("1st", "[1st]")]
    [TestCase("@x", "[@x]")]
    [TestCase("#x", "[#x]")]
    [TestCase("Order", "[Order]")]
    [TestCase("order", "[order]")]
    [TestCase("Within", "[Within]")]
    [TestCase("Café", "[Café]")]
    public void APart_IsBracketedOnlyWhereDdlCannotTakeItBare(string name, string expected)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        var quoted = Quote(cmd, name);
        Assert.That(quoted, Is.EqualTo(expected));

        cmd.CommandText = $"SELECT 1 AS {quoted}";
        Assert.DoesNotThrow(() => cmd.ExecuteScalar(), $"{quoted} parses as one name");
    }

    // Under a Turkish collation UPPER('index') carries a dotted capital I and matches no keyword, so the keyword test must not
    // depend on the database's collation.
    [Test]
    public void AKeyword_IsBracketed_InADatabaseWithATurkishCollation()
    {
        var database = $"QuoteNameTr_{Guid.NewGuid():N}"[..30];
        using var master = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        master.Open();
        using var cmd = master.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE [{database}] COLLATE Turkish_CI_AS";
        cmd.ExecuteNonQuery();
        try
        {
            master.ChangeDatabase(database);
            cmd.CommandText = "CREATE SCHEMA SchemaSmith";
            cmd.ExecuteNonQuery();
            foreach (var batch in Regex.Split(ResourceLoader.Load("SchemaSmith.fn_QuoteNameIfNeeded.sql", Platform.SqlServer), @"^\s*GO\s*$", RegexOptions.Multiline))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                cmd.CommandText = batch;
                cmd.ExecuteNonQuery();
            }

            Assert.Multiple(() =>
            {
                Assert.That(Quote(cmd, "index"), Is.EqualTo("[index]"));
                Assert.That(Quote(cmd, "if"), Is.EqualTo("[if]"));
                Assert.That(Quote(cmd, "Code"), Is.EqualTo("Code"));
            });
        }
        finally
        {
            master.ChangeDatabase("master");
            cmd.CommandText = $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];";
            cmd.ExecuteNonQuery();
        }
    }
}
