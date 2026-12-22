// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using MySqlConnector;
using Npgsql;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// The four engine fixtures publish into one shared Target:ConnectionProperties section. Whatever order they run in, each
/// engine's connections hold only its own properties: a sibling's key either breaks its driver or changes its behaviour
/// without a word. Needs no server.
/// </summary>
[TestFixture]
[Category("NoDatabase")]
public class SharedTargetConnectionPropertiesTests
{
    private static readonly IConfigurationRoot Settings =
        new ConfigurationBuilder().AddJsonFile(Path.Join(AppContext.BaseDirectory, "test.settings.json")).Build();

    // What each fixture publishes: its section of test.settings.json, and Pooling off on the MySQL family.
    private static Dictionary<string, string> Own(Platform platform) => platform switch
    {
        Platform.SqlServer => ConnectionString.ReadProperties(Settings, "SqlServer:ConnectionProperties"),
        Platform.PostgreSQL => ConnectionString.ReadProperties(Settings, "PostgreSQL:ConnectionProperties"),
        Platform.MySQL => new Dictionary<string, string>(ConnectionString.ReadProperties(Settings, "MySQL:ConnectionProperties")) { ["Pooling"] = "false" },
        _ => new Dictionary<string, string>(ConnectionString.ReadProperties(Settings, "MariaDB:ConnectionProperties")) { ["Pooling"] = "false" }
    };

    private static readonly Platform[] Engines = [Platform.SqlServer, Platform.PostgreSQL, Platform.MySQL, Platform.MariaDb];

    private static IEnumerable<Platform[]> Orders(Platform[] items) =>
        items.Length <= 1 ? [items] : items.SelectMany(first => Orders(items.Where(i => i != first).ToArray()).Select(rest => new[] { first }.Concat(rest).ToArray()));

    private static void Parse(Platform platform, string connectionString)
    {
        switch (platform)
        {
            case Platform.SqlServer: _ = new SqlConnectionStringBuilder(connectionString); break;
            case Platform.PostgreSQL: _ = new NpgsqlConnectionStringBuilder(connectionString); break;
            default: _ = new MySqlConnectionStringBuilder(connectionString); break;
        }
    }

    [Test]
    public void InEveryOrder_EachEnginesConnectionsHoldOnlyItsOwnProperties()
    {
        Assert.That(Own(Platform.PostgreSQL).Keys, Is.Not.Empty, "setup: PostgreSQL's test settings carry properties of their own");
        foreach (var order in Orders(Engines))
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
            foreach (var engine in order)
            {
                SharedTargetConnectionProperties.Replace(config, Own(engine));
                var published = ConnectionString.ReadProperties(config, SharedTargetConnectionProperties.Section);
                var built = ConnectionString.Build(engine, "127.0.0.1", "db", "user", "pw", "1", published);
                var after = string.Join(" then ", order.TakeWhile(e => e != engine));
                Assert.Multiple(() =>
                {
                    Assert.That(published, Is.EquivalentTo(Own(engine)), $"{engine} after {after}");
                    Assert.DoesNotThrow(() => Parse(engine, built), $"{engine}'s driver reads its string after {after}: {built}");
                });
            }
        }
    }

    // Only the engine fixtures write the shared section, and only through the helper.
    [TestCase("Schema/Schema.IntegrationTests/MySQL/FixtureSetup.cs")]
    [TestCase("Schema/Schema.IntegrationTests/MariaDb/FixtureSetup.cs")]
    [TestCase("SchemaQuench/SchemaQuench.IntegrationTests/SqlServer/FixtureSetup.cs")]
    [TestCase("SchemaQuench/SchemaQuench.IntegrationTests/PostgreSQL/FixtureSetup.cs")]
    public void AnEngineFixture_PublishesItsConnectionPropertiesThroughTheHelper(string path)
    {
        var root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Join(root, ".git"))) root = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar))!;
        var text = File.ReadAllText(Path.Join(root, path));
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Contain("SharedTargetConnectionProperties.Replace(config"));
            Assert.That(text, Does.Not.Contain("config[$\"Target:ConnectionProperties:").And.Not.Contain("config[\"Target:ConnectionProperties:"),
                "a direct write leaves a sibling engine's keys in place");
        });
    }
}
