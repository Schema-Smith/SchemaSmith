// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using NUnit.Framework;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

/// <summary>
/// The masks hold whatever the host's regional settings. Under a Turkish culture a case-insensitive match folds I to a
/// dotless ı, so a pattern written in lower case stopped matching IDENTIFIED and a secret reached the log in clear.
/// </summary>
[TestFixture]
[NonParallelizable] // the thread culture is changed for each test
public class LogScrubberCultureTests
{
    private CultureInfo _saved;

    [SetUp]
    public void UseTurkish()
    {
        _saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
        Assert.That("i".ToUpper(), Is.EqualTo("İ"), "sentinel: the Turkish culture must be in force, or these tests prove nothing");
    }

    [TearDown]
    public void Restore() => CultureInfo.CurrentCulture = _saved;

    [TestCase("CREATE USER 'app'@'%' IDENTIFIED BY 'my;secret';", "CREATE USER 'app'@'%' IDENTIFIED BY ***;")]
    [TestCase("ALTER USER 'app'@'%' IDENTIFIED WITH caching_sha2_password BY 'my;secret';", "ALTER USER 'app'@'%' IDENTIFIED WITH caching_sha2_password BY ***;")]
    [TestCase("ALTER USER u IDENTIFIED BY 'n;ew' REPLACE 'o;ld';", "ALTER USER u IDENTIFIED BY *** REPLACE ***;")]
    public void ASecretInAStatement_IsMasked_UnderATurkishCulture(string text, string expected)
    {
        Assert.That(LogScrubber.ScrubConnectionStringSubfields(text), Is.EqualTo(expected));
    }

    [TestCase("IMAPS://mailer:my-secret@mail.example.com/inbox", "IMAPS://mailer:***@mail.example.com/inbox")]
    [TestCase("SFTP://deploy:my-secret@files.example.com", "SFTP://deploy:***@files.example.com")]
    public void ACredentialInAUrl_IsMasked_UnderATurkishCulture(string text, string expected)
    {
        Assert.That(LogScrubber.ScrubConnectionStringSubfields(text), Is.EqualTo(expected));
    }
}
