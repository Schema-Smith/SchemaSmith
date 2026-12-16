// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.PostgreSQL;

/// <summary>
/// GenerateTableJSON for a table that is not there returns nothing, as it does on the other engines. Two warnings it checks
/// before building the JSON resolved the name with ::regclass, which raised "relation does not exist" first.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class GenerateTableJsonMissingTableTests
{
    [Test]
    public void ATableThatIsNotThere_ReturnsNothing_RatherThanAnError()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT \"SchemaSmith\".\"GenerateTableJSON\"('public', 'no_table_{Guid.NewGuid():N}')";

        object result = null;
        Assert.DoesNotThrow(() => result = cmd.ExecuteScalar());
        Assert.That(result, Is.EqualTo(DBNull.Value));
    }
}
