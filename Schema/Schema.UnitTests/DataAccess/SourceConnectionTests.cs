// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using Schema.DataAccess;
using Schema.Domain;

namespace Schema.UnitTests.DataAccess;

[TestFixture]
public class SourceConnectionTests
{
    // The engine's own code says which setting is wrong: a database that does not exist or may not be used, or a login it
    // refused.
    [TestCase(Platform.SqlServer, 4060, null, SourceConnection.FailureKind.UnknownDatabase)]
    [TestCase(Platform.SqlServer, 18456, null, SourceConnection.FailureKind.Credentials)]
    [TestCase(Platform.PostgreSQL, null, "3D000", SourceConnection.FailureKind.UnknownDatabase)]
    [TestCase(Platform.PostgreSQL, null, "42501", SourceConnection.FailureKind.UnknownDatabase)]
    [TestCase(Platform.PostgreSQL, null, "28P01", SourceConnection.FailureKind.Credentials)]
    [TestCase(Platform.PostgreSQL, null, "28000", SourceConnection.FailureKind.Credentials)]
    [TestCase(Platform.MySQL, 1049, null, SourceConnection.FailureKind.UnknownDatabase)]
    [TestCase(Platform.MySQL, 1044, null, SourceConnection.FailureKind.UnknownDatabase)]
    [TestCase(Platform.MySQL, 1045, null, SourceConnection.FailureKind.Credentials)]
    [TestCase(Platform.MariaDb, 1049, null, SourceConnection.FailureKind.UnknownDatabase)]
    [TestCase(Platform.MariaDb, 1045, null, SourceConnection.FailureKind.Credentials)]
    [TestCase(Platform.MySQL, 1042, null, SourceConnection.FailureKind.Other)]
    [TestCase(Platform.SqlServer, 53, null, SourceConnection.FailureKind.Other)]
    [TestCase(Platform.PostgreSQL, null, null, SourceConnection.FailureKind.Other)]
    public void KindOf_ReadsTheEnginesCode(Platform platform, int? number, string sqlState, SourceConnection.FailureKind expected)
    {
        Assert.That(SourceConnection.KindOf(platform, number, sqlState), Is.EqualTo(expected));
    }

    [TestCase(SourceConnection.FailureKind.UnknownDatabase, "Check Source:Database, and that Source:User may connect to it.")]
    [TestCase(SourceConnection.FailureKind.Credentials, "Check Source:User and Source:Password.")]
    [TestCase(SourceConnection.FailureKind.Other, "Check Source:Server, Source:Port and Source:ConnectionProperties.")]
    public void Message_KeepsTheReleasedLead_AndNamesTheSettingToCheck(SourceConnection.FailureKind kind, string check)
    {
        var message = SourceConnection.Message("sales", "Unknown database 'sales'", kind, fromOverride: false);

        Assert.That(message, Is.EqualTo($"Unable to connect to the source database sales: Unknown database 'sales'. {check}"));
    }

    [Test]
    public void Message_FromAConnectionStringOverride_PointsAtTheOverride()
    {
        var message = SourceConnection.Message("sales", "Login failed for user 'x'.", SourceConnection.FailureKind.Credentials, fromOverride: true);

        Assert.That(message, Is.EqualTo("Unable to connect to the source database sales: Login failed for user 'x'. Check --ConnectionString."));
    }

    [Test]
    public void Message_KeepsTheEnginesWordsOnOneLine()
    {
        var message = SourceConnection.Message("d", "first\r\nsecond.", SourceConnection.FailureKind.Other, fromOverride: false);

        Assert.That(message, Does.StartWith("Unable to connect to the source database d: first second. Check"));
        Assert.That(message, Does.Not.Contain("\n"));
    }
}
