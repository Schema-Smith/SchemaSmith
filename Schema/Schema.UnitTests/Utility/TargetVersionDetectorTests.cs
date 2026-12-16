// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using NSubstitute;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility
{
    [TestFixture]
    public class TargetVersionDetectorTests
    {
        private static IDbCommand CommandReturning(object scalar)
        {
            var cmd = Substitute.For<IDbCommand>();
            cmd.ExecuteScalar().Returns(scalar);
            return cmd;
        }

        [TestCase(Platform.PostgreSQL, "160004", 16)]
        [TestCase(Platform.MySQL, "8.0.36", 800)]
        [TestCase(Platform.SqlServer, "16", 16)]
        public void Detect_ParsesScalar_ToComparable(Platform platform, string raw, int expected)
        {
            var cmd = CommandReturning(raw);

            var info = TargetVersionDetector.Detect(cmd, platform);

            Assert.That(info.Platform, Is.EqualTo(platform));
            Assert.That(info.RawVersion, Is.EqualTo(raw));
            Assert.That(info.ServerComparable, Is.EqualTo(expected));
        }

        [TestCase("10.6.27-MariaDB", 1006)]
        [TestCase("11.4.2-MariaDB-1:11.4.2+maria~ubu2404", 1104)]
        public void Detect_MariaDb_ParsesVersion(string raw, int expected)
        {
            var cmd = CommandReturning(raw);

            var info = TargetVersionDetector.Detect(cmd, Platform.MariaDb);

            Assert.That(info.ServerComparable, Is.EqualTo(expected));
        }

        [TestCase(Platform.SqlServer, "16.0.4135.4", "16.0.4135.4")]
        [TestCase(Platform.MariaDb, "11.4.13-MariaDB-ubu2404", "11.4.13-MariaDB-ubu2404")]
        [TestCase(Platform.MySQL, " 8.0.46 ", "8.0.46")]
        public void VersionText_IsTheEnginesOwnString(Platform platform, string raw, string expected)
        {
            Assert.That(TargetVersionDetector.VersionText(new TargetVersionInfo(platform, raw, 0), null), Is.EqualTo(expected));
        }

        [Test]
        public void VersionText_PostgreSql_IsTheFirstWordOfServerVersion()
        {
            var facts = TargetVersionDetector.ParseServerFacts(Platform.PostgreSQL, "16.4 (Debian 16.4-1.pgdg120+2)");

            Assert.That(TargetVersionDetector.VersionText(new TargetVersionInfo(Platform.PostgreSQL, "160004", 16), facts), Is.EqualTo("16.4"));
        }

        [TestCase("160004", "16.4")]
        [TestCase("120022", "12.22")]
        public void VersionText_PostgreSql_WithoutTheServersWords_IsMajorMinorOfTheNumber(string raw, string expected)
        {
            Assert.That(TargetVersionDetector.VersionText(new TargetVersionInfo(Platform.PostgreSQL, raw, 0), null), Is.EqualTo(expected));
        }

        [TestCase(Platform.SqlServer, "SERVERPROPERTY('EngineEdition')")]
        [TestCase(Platform.SqlServer, "SERVERPROPERTY('Edition')")]
        [TestCase(Platform.PostgreSQL, "current_setting('server_version')")]
        [TestCase(Platform.MySQL, "@@version_comment")]
        [TestCase(Platform.MariaDb, "@@version_comment")]
        public void DetectServerFacts_AsksTheEngine(Platform platform, string asked)
        {
            var cmd = CommandReturning(null);

            TargetVersionDetector.DetectServerFacts(cmd, platform);

            Assert.That(cmd.CommandText, Does.Contain(asked));
        }

        [TestCase("3 Developer Edition (64-bit)", "Developer", "Developer Edition (64-bit)")]
        [TestCase("3 Enterprise Developer Edition (64-bit)", "Developer", "Enterprise Developer Edition (64-bit)")]
        [TestCase("2 Standard Developer Edition (64-bit)", "Developer", "Standard Developer Edition (64-bit)")]
        [TestCase("3 Enterprise Evaluation Edition (64-bit)", "Evaluation", "Enterprise Evaluation Edition (64-bit)")]
        [TestCase("3 Enterprise Edition: Core-based Licensing (64-bit)", "Enterprise", "Enterprise Edition: Core-based Licensing (64-bit)")]
        [TestCase("2 Standard Edition (64-bit)", "Standard", "Standard Edition (64-bit)")]
        [TestCase("2 Web Edition (64-bit)", "Web", "Web Edition (64-bit)")]
        [TestCase("4 Express Edition with Advanced Services (64-bit)", "Express", "Express Edition with Advanced Services (64-bit)")]
        [TestCase("5 SQL Azure", "AzureSqlDatabase", "SQL Azure")]
        [TestCase("8 SQL Azure", "ManagedInstance", "SQL Azure")]
        [TestCase("3 Some Future Name", "Enterprise", "Some Future Name")]
        [TestCase("9 Azure SQL Edge", null, "Azure SQL Edge")]
        public void ParseServerFacts_SqlServer_GivesTheEditionTokenAndTheEnginesWords(string raw, string token, string text)
        {
            var facts = TargetVersionDetector.ParseServerFacts(Platform.SqlServer, raw);

            Assert.That(facts, Is.EqualTo(new ServerEngineFacts(null, token, text)));
        }

        [TestCase(Platform.MySQL, "MySQL Community Server - GPL", "Community")]
        [TestCase(Platform.MySQL, "MySQL Enterprise Server - Commercial", "Enterprise")]
        [TestCase(Platform.MySQL, "Source distribution", null)]
        [TestCase(Platform.MariaDb, "mariadb.org binary distribution", null)]
        [TestCase(Platform.MariaDb, "MariaDB Enterprise Server", null)]
        public void ParseServerFacts_MySqlFamily_NamesAnEditionOnlyOnMySql(Platform platform, string comment, string token)
        {
            var facts = TargetVersionDetector.ParseServerFacts(platform, comment);

            Assert.That(facts, Is.EqualTo(new ServerEngineFacts(null, token, comment)));
        }

        [TestCase(Platform.SqlServer)]
        [TestCase(Platform.PostgreSQL)]
        [TestCase(Platform.MySQL)]
        public void ParseServerFacts_NothingRead_IsAllNull(Platform platform)
        {
            Assert.That(TargetVersionDetector.ParseServerFacts(platform, "  "), Is.EqualTo(new ServerEngineFacts(null, null, null)));
        }

        [Test]
        public void Detect_MariaDbPlatform_NonMariaDbServer_Throws()
        {
            var cmd = CommandReturning("8.0.36");

            var ex = Assert.Throws<RunFailedException>(() => TargetVersionDetector.Detect(cmd, Platform.MariaDb));
            Assert.That(ex!.Message, Does.Contain("does not appear to be MariaDB"));
        }

        [Test]
        public void Detect_MySqlPlatform_MariaDbServer_Throws()
        {
            var cmd = CommandReturning("11.4.2-MariaDB");

            var ex = Assert.Throws<RunFailedException>(() => TargetVersionDetector.Detect(cmd, Platform.MySQL));
            Assert.That(ex!.Message, Does.Contain("appears to be MariaDB"));
        }

        [Test]
        public void Detect_Throws_WhenScalarNull()
        {
            var cmd = CommandReturning(null);

            var ex = Assert.Throws<RunFailedException>(() => TargetVersionDetector.Detect(cmd, Platform.PostgreSQL));
            Assert.That(ex!.Message, Does.Contain("Unable to determine"));
        }

        [Test]
        public void Detect_Throws_WhenScalarUnparseable()
        {
            var cmd = CommandReturning("garbage");
            var ex = Assert.Throws<RunFailedException>(() => TargetVersionDetector.Detect(cmd, Platform.SqlServer));
            Assert.That(ex!.Message, Does.Contain("Unable to determine"));
        }

        [Test]
        public void Detect_SqlServer_WithDatabaseName_CapturesCompatibilityLevel()
        {
            var cmd = Substitute.For<IDbCommand>();
            cmd.ExecuteScalar().Returns("14", 130);   // version query -> 14, compat query -> 130

            var info = TargetVersionDetector.Detect(cmd, Platform.SqlServer, "MyDb");

            Assert.That(info.ServerComparable, Is.EqualTo(14));
            Assert.That(info.CompatibilityLevel, Is.EqualTo(130));
        }

        [Test]
        public void Detect_SqlServer_WithoutDatabaseName_LeavesCompatibilityLevelNull()
        {
            var cmd = CommandReturning("14");

            var info = TargetVersionDetector.Detect(cmd, Platform.SqlServer);

            Assert.That(info.CompatibilityLevel, Is.Null);
        }

        [Test]
        public void Detect_PostgreSql_WithDatabaseName_LeavesCompatibilityLevelNull()
        {
            var cmd = CommandReturning("160004");

            var info = TargetVersionDetector.Detect(cmd, Platform.PostgreSQL, "MyDb");

            Assert.That(info.CompatibilityLevel, Is.Null);
        }

        [TestCase(Platform.PostgreSQL, "160004", 16)]
        [TestCase(Platform.SqlServer, "16", 16)]
        [TestCase(Platform.MariaDb, "10.6.27-MariaDB", 1006)]
        public void TryDetect_ParsesScalar_ToComparable(Platform platform, string raw, int expected)
        {
            var info = TargetVersionDetector.TryDetect(CommandReturning(raw), platform);

            Assert.That(info, Is.Not.Null);
            Assert.That(info!.ServerComparable, Is.EqualTo(expected));
        }

        [Test]
        public void TryDetect_ReturnsNull_WhenScalarNull()
        {
            Assert.That(TargetVersionDetector.TryDetect(CommandReturning(null), Platform.SqlServer), Is.Null);
        }

        [Test]
        public void TryDetect_ReturnsNull_WhenScalarUnparseable()
        {
            Assert.That(TargetVersionDetector.TryDetect(CommandReturning("garbage"), Platform.SqlServer), Is.Null);
        }

        [Test]
        public void TryDetect_ReturnsNull_WhenEngineAmbiguous()
        {
            // MariaDB platform but a non-MariaDB server string — Detect throws, TryDetect returns null.
            Assert.That(TargetVersionDetector.TryDetect(CommandReturning("8.0.36"), Platform.MariaDb), Is.Null);
        }

        [Test]
        public void TryDetect_SqlServer_WithDatabaseName_CapturesCompatibilityLevel()
        {
            var cmd = Substitute.For<IDbCommand>();
            cmd.ExecuteScalar().Returns("10", 100);   // version query -> 10, compat query -> 100

            var info = TargetVersionDetector.TryDetect(cmd, Platform.SqlServer, "MyDb");

            Assert.That(info, Is.Not.Null);
            Assert.That(info!.ServerComparable, Is.EqualTo(10));
            Assert.That(info.CompatibilityLevel, Is.EqualTo(100));
        }

        [Test]
        public void GetVersionQuery_Throws_OnUnknownPlatform()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => TargetVersionDetector.GetVersionQuery((Platform)999));
        }

        [Test]
        public void GetVersionQuery_IsPlatformSpecific()
        {
            Assert.That(TargetVersionDetector.GetVersionQuery(Platform.SqlServer), Does.Contain("ProductVersion"));
            Assert.That(TargetVersionDetector.GetVersionQuery(Platform.PostgreSQL), Does.Contain("server_version_num"));
            Assert.That(TargetVersionDetector.GetVersionQuery(Platform.MySQL), Does.Contain("VERSION()"));
            Assert.That(TargetVersionDetector.GetVersionQuery(Platform.MariaDb), Does.Contain("VERSION()"));
        }
    }
}
