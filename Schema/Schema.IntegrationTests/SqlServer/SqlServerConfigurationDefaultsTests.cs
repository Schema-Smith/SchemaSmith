// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Settings;

namespace Schema.IntegrationTests.SqlServer;

// A configuration option with no default in SqlServerConfigurationDescriptor reads as default whatever its value, so
// extraction without an allowlist never captures it when it is changed: 37 of SQL Server 2022's 97 options were missed
// that way. Each SQL Server version adds options, and this fails for one the list does not know yet.
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class SqlServerConfigurationDefaultsTests
{
    [Test]
    public void EveryConfigurationOptionTheServerReports_HasAFreshServerDefault()
    {
        var names = new List<string>();
        using (var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(FixtureSetup.GetMainDbConnectionString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sys.configurations";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) names.Add(reader.GetString(0));
        }

        var unknown = names.Where(n => !SqlServerConfigurationDescriptor.Defaults.ContainsKey(n) && !SqlServerConfigurationDescriptor.MachineIdentity.Contains(n));
        Assert.Multiple(() =>
        {
            Assert.That(names, Is.Not.Empty, "setup: the server reported its options");
            Assert.That(unknown, Is.Empty, "add each option's value on a freshly installed server of this version to SqlServerConfigurationDescriptor.Defaults");
        });
    }
}
