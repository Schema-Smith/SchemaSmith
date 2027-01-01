// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility
{
    [TestFixture]
    public class VersionHelperTests
    {
        [TestCase("5.7.16", Platform.MySQL, true)]
        [TestCase("5.7.22-log", Platform.MySQL, true)]
        [TestCase("5.7.23", Platform.MySQL, false)]
        [TestCase("8.0.11", Platform.MySQL, false)]
        [TestCase("10.2.13-MariaDB", Platform.MariaDb, true)]
        [TestCase("10.2.16-MariaDB-log", Platform.MariaDb, true)]
        [TestCase("10.2.17-MariaDB", Platform.MariaDb, false)]
        [TestCase("", Platform.MySQL, false)]
        [TestCase(null, Platform.MariaDb, false)]
        public void RoutineCreatorGetsNoRights_OnlyOnTheVersionsThatLeaveThemOut(string version, Platform platform, bool expected)
            => Assert.That(VersionHelper.RoutineCreatorGetsNoRights(version, platform), Is.EqualTo(expected));

        [TestCase("2017", Platform.SqlServer, 14)]
        [TestCase("2019", Platform.SqlServer, 15)]
        [TestCase("2022", Platform.SqlServer, 16)]
        [TestCase("2025", Platform.SqlServer, 17)]
        [TestCase("2008", Platform.SqlServer, 10)]   // floor lowered to 2008 — years 2008-2016 declarable again
        [TestCase("2012", Platform.SqlServer, 11)]
        [TestCase("2014", Platform.SqlServer, 12)]
        [TestCase("2016", Platform.SqlServer, 13)]
        [TestCase("15", Platform.SqlServer, 15)]   // already-a-major declaration
        [TestCase("16", Platform.PostgreSQL, 16)]
        [TestCase("15.3", Platform.PostgreSQL, 15)]
        [TestCase("8.0", Platform.MySQL, 800)]
        [TestCase("8.4", Platform.MySQL, 804)]
        [TestCase("8", Platform.MySQL, 800)]
        [TestCase("10.6", Platform.MariaDb, 1006)]
        [TestCase("11.4", Platform.MariaDb, 1104)]
        [TestCase("18beta1", Platform.PostgreSQL, 18)]   // a pre-release of 18 is 18, not an unreadable gate
        [TestCase("19devel", Platform.PostgreSQL, 19)]
        public void ParseDeclaredVersion_NormalizesToComparable(string version, Platform platform, int expected)
        {
            Assert.That(VersionHelper.ParseDeclaredVersion(version, platform), Is.EqualTo(expected));
        }

        [TestCase("not-a-version", Platform.SqlServer)]
        [TestCase("", Platform.PostgreSQL)]
        public void ParseDeclaredVersion_ReturnsNull_WhenUnparseable(string version, Platform platform)
        {
            Assert.That(VersionHelper.ParseDeclaredVersion(version, platform), Is.Null);
        }

        [TestCase("not-a-version", Platform.PostgreSQL)]
        [TestCase("", Platform.MySQL)]
        public void ParseDetectedVersion_ReturnsNull_WhenUnparseable(string raw, Platform platform)
        {
            Assert.That(VersionHelper.ParseDetectedVersion(raw, platform), Is.Null);
        }

        [TestCase("160004", Platform.PostgreSQL, 16)]
        [TestCase("150010", Platform.PostgreSQL, 15)]
        [TestCase("8.0.36", Platform.MySQL, 800)]
        [TestCase("8.4.1", Platform.MySQL, 804)]
        [TestCase("16", Platform.SqlServer, 16)]
        [TestCase("10.50.4000.0", Platform.SqlServer, 10)] // SERVERPROPERTY('ProductVersion') on 2008 R2 -> major 10
        [TestCase("16.0.1000.6", Platform.SqlServer, 16)]  // ProductVersion on 2022 -> major 16
        [TestCase("17.0.4075.5", Platform.SqlServer, 17)]  // ProductVersion on 2025 -> major 17
        [TestCase("10.6.27-MariaDB", Platform.MariaDb, 1006)]
        [TestCase("11.4.2-MariaDB-1:11.4.2+maria~ubu2404", Platform.MariaDb, 1104)]
        public void ParseDetectedVersion_NormalizesToComparable(string raw, Platform platform, int expected)
        {
            Assert.That(VersionHelper.ParseDetectedVersion(raw, platform), Is.EqualTo(expected));
        }

        [TestCase(16, 17, false)]
        [TestCase(17, 17, true)]
        [TestCase(16, 15, true)]
        public void IsAtLeast_ComparesComparables(int detected, int required, bool expected)
        {
            Assert.That(VersionHelper.IsAtLeast(detected, required), Is.EqualTo(expected));
        }

        // Years below 2008 (not in the year map) are not declarable — the floor is 2008.
        [TestCase("2005", Platform.SqlServer)]
        [TestCase("2000", Platform.SqlServer)]
        public void ParseDeclaredVersion_BelowFloorYear_ReturnsNull(string version, Platform platform)
        {
            Assert.That(VersionHelper.ParseDeclaredVersion(version, platform), Is.Null);
        }

        [TestCase(Platform.SqlServer, "2008 (major 10)")]
        [TestCase(Platform.PostgreSQL, "12")]
        [TestCase(Platform.MySQL, "5.7.16 / 8.0.11")]
        [TestCase(Platform.MariaDb, "10.2.13")]
        public void HardFloorDisplay_MatchesSupportedFloorsTable(Platform platform, string expected)
        {
            Assert.That(VersionHelper.HardFloorDisplay(platform), Is.EqualTo(expected));
        }

        [TestCase(Platform.PostgreSQL, "160013", 16, "16")]   // raw server_version_num -> major
        [TestCase(Platform.SqlServer, "16", 16, "16")]
        [TestCase(Platform.MySQL, "8.0.36", 800, "8.0.36")]
        [TestCase(Platform.MariaDb, "10.6.27-MariaDB", 1006, "10.6.27-MariaDB")]
        public void DisplayVersion_NormalizesPostgresRawNum(Platform platform, string raw, int comparable, string expected)
        {
            var info = new TargetVersionInfo(platform, raw, comparable);
            Assert.That(VersionHelper.DisplayVersion(info), Is.EqualTo(expected));
        }

        // The MySQL family's patch, which the major*100+minor comparable cannot see.
        [TestCase("8.0.23", Platform.MySQL, 80023)]
        [TestCase("8.0.23-log", Platform.MySQL, 80023)]
        [TestCase("5.7.21", Platform.MySQL, 50721)]
        [TestCase("8.0.11-0ubuntu0.20.04.1", Platform.MySQL, 80011)]
        [TestCase("26.7.0", Platform.MySQL, 260700)]      // calendar versioning
        [TestCase("8.0", Platform.MySQL, 80000)]
        [TestCase("10.5.2-MariaDB", Platform.MariaDb, 100502)]
        [TestCase("11.4.2-MariaDB-1:11.4.2+maria~ubu2404", Platform.MariaDb, 110402)]
        public void ParsePatchComparable_ReadsMajorMinorPatch(string raw, Platform platform, int expected)
        {
            Assert.That(VersionHelper.ParsePatchComparable(raw, platform), Is.EqualTo(expected));
        }

        // A MinimumVersion of 8.0.30 used to read as 800, so any 8.0 server met it.
        [TestCase("8.0.22", "8.0.30", false)]
        [TestCase("8.0.30", "8.0.30", true)]
        [TestCase("8.4.0", "8.0.30", true)]
        [TestCase("8.0.22", "8.0", true)]
        [TestCase("5.7.44", "8.0", false)]
        [TestCase("8.0.11", "8.0.23", false)]
        [TestCase("8.0.11", "8.0.11", true)]
        public void MeetsDeclaredVersion_MySql_ComparesADeclaredPatch(string detected, string declared, bool expected)
        {
            var info = new TargetVersionInfo(Platform.MySQL, detected, VersionHelper.ParseDetectedVersion(detected, Platform.MySQL)!.Value);
            var required = VersionHelper.ParseDeclaredVersion(declared, Platform.MySQL)!.Value;
            Assert.That(VersionHelper.MeetsDeclaredVersion(info, declared, required), Is.EqualTo(expected));
        }

        [TestCase("10.6.11-MariaDB", "10.6.12", false)]
        [TestCase("10.6.12-MariaDB-1:10.6.12+maria~ubu2004", "10.6.12", true)]
        public void MeetsDeclaredVersion_MariaDb_ComparesADeclaredPatch(string detected, string declared, bool expected)
        {
            var info = new TargetVersionInfo(Platform.MariaDb, detected, VersionHelper.ParseDetectedVersion(detected, Platform.MariaDb)!.Value);
            var required = VersionHelper.ParseDeclaredVersion(declared, Platform.MariaDb)!.Value;
            Assert.That(VersionHelper.MeetsDeclaredVersion(info, declared, required), Is.EqualTo(expected));
        }

        [TestCase(Platform.SqlServer, "16.0.1000.6")]
        [TestCase(Platform.PostgreSQL, "160004")]
        public void ParsePatchComparable_IsMySqlFamilyOnly(Platform platform, string raw)
        {
            Assert.That(VersionHelper.ParsePatchComparable(raw, platform), Is.Null);
        }

        // The MySQL floor is each line's oldest GA that can still be run: 5.7.16 and 8.0.11.
        [TestCase("5.6.51", true)]
        [TestCase("5.7.15", true)]
        [TestCase("5.7.16", false)]
        [TestCase("5.7.21", false)]
        [TestCase("5.7.22", false)]
        [TestCase("5.7.44", false)]
        [TestCase("8.0.4", true)]
        [TestCase("8.0.10", true)]
        [TestCase("8.0.11", false)]
        [TestCase("8.0.12", false)]
        [TestCase("8.0.22", false)]
        [TestCase("8.0.23", false)]
        [TestCase("8.4.0", false)]
        [TestCase("9.0.1", false)]
        [TestCase("26.7.0", false)]
        public void IsBelowFloor_MySql_IsPatchAware(string raw, bool expected)
        {
            var info = new TargetVersionInfo(Platform.MySQL, raw, VersionHelper.ParseDetectedVersion(raw, Platform.MySQL)!.Value);
            Assert.That(VersionHelper.IsBelowFloor(info), Is.EqualTo(expected));
        }

        [TestCase(Platform.MariaDb, "10.1.48-MariaDB", true)]
        [TestCase(Platform.MariaDb, "10.2.6-MariaDB", true)]
        [TestCase(Platform.MariaDb, "10.2.7-MariaDB", true)]
        [TestCase(Platform.MariaDb, "10.2.8-MariaDB", true)]
        [TestCase(Platform.MariaDb, "10.2.9-MariaDB", true)]
        [TestCase(Platform.MariaDb, "10.2.12-MariaDB", true)]
        [TestCase(Platform.MariaDb, "10.2.13-MariaDB", false)]
        [TestCase(Platform.MariaDb, "10.2.44-MariaDB-1:10.2.44+maria~bionic", false)]
        [TestCase(Platform.SqlServer, "9.0.5000.0", true)]
        [TestCase(Platform.SqlServer, "10.50.4000.0", false)]
        [TestCase(Platform.SqlServer, "10.0.1600.22", false)]  // 2008, the floor
        [TestCase(Platform.SqlServer, "16.0.1000.6", false)]
        [TestCase(Platform.PostgreSQL, "110022", true)]   // server_version_num
        [TestCase(Platform.PostgreSQL, "120000", false)]
        public void IsBelowFloor_OtherEngines_KeepTheirFloors(Platform platform, string raw, bool expected)
        {
            var info = new TargetVersionInfo(platform, raw, VersionHelper.ParseDetectedVersion(raw, platform)!.Value);
            Assert.That(VersionHelper.IsBelowFloor(info), Is.EqualTo(expected));
        }
    }
}
