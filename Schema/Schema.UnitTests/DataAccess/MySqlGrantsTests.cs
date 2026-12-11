// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.DataAccess;

namespace Schema.UnitTests.DataAccess;

/// <summary>SHOW GRANTS lines as measured on MySQL 8.0/8.4 and MariaDB 10.6/11.4 for an account whose rights come through a role.</summary>
[TestFixture]
public class MySqlGrantsTests
{
    private static readonly string[] Routine = ["CREATE ROUTINE", "ALTER ROUTINE", "EXECUTE"];

    // MySQL folds the active role's rights into the account's own lines.
    [TestCase("GRANT ALL PRIVILEGES ON `appdb`.* TO `roley`@`%`", "appdb", true)]
    // MariaDB lists the current role's lines, to the role.
    [TestCase("GRANT ALL PRIVILEGES ON `appdb`.* TO `r_app`", "appdb", true)]
    [TestCase("GRANT EXECUTE, ALTER ROUTINE ON `my\\_app`.* TO `r_app`", "my_app", true)]
    // '\_' is a literal underscore, not "any one character".
    [TestCase("GRANT EXECUTE, ALTER ROUTINE ON `my\\_app`.* TO `r_app`", "myXapp", false)]
    [TestCase("GRANT ALL PRIVILEGES ON `app%`.* TO `wild`@`%`", "appdb", true)]
    [TestCase("GRANT ALL PRIVILEGES ON `app%`.* TO `wild`@`%`", "other", false)]
    [TestCase("GRANT SELECT, INSERT ON *.* TO `u`@`%`", "appdb", false)]
    [TestCase("GRANT EXECUTE ON *.* TO `u`@`%`", "appdb", true)]
    [TestCase("GRANT ALL PRIVILEGES ON `a``b`.* TO `u`@`%`", "a`b", true)]
    [TestCase("GRANT ALL PRIVILEGES ON `appdb`.* TO `u`@`%`", "AppDb", false)]
    public void ARightOnTheDatabase_IsReadFromItsLine(string line, string database, bool holds) =>
        Assert.That(MySqlGrants.Holds([line], database, Routine), Is.EqualTo(holds));

    // A server that folds names (lower_case_table_names 1 or 2) states a database grant in lowercase whatever the GRANT said
    // (measured on MySQL 8.0 and MariaDB 11.4 at 1: a grant on `TestMain_Probe`.* shows as `testmain_probe`.*), and cannot
    // hold two databases that differ only in case, so there a pattern covers the configured name without case. At 0 a
    // database name is exact, and a lowercase grant does not cover a mixed-case database.
    [TestCase(0, "GRANT SELECT ON `testmain_probe`.* TO `u`@`%`", "TestMain_Probe", false)]
    [TestCase(1, "GRANT SELECT ON `testmain_probe`.* TO `u`@`%`", "TestMain_Probe", true)]
    [TestCase(2, "GRANT SELECT ON `testmain_probe`.* TO `u`@`%`", "TestMain_Probe", true)]
    [TestCase(0, "GRANT SELECT ON `TestMain_Probe`.* TO `u`@`%`", "TestMain_Probe", true)]
    [TestCase(0, "GRANT SELECT ON `TestMain_Probe`.* TO `u`@`%`", "testmain_probe", false)]
    [TestCase(1, "GRANT SELECT ON `TestMain_Probe`.* TO `u`@`%`", "testmain_probe", true)]
    [TestCase(2, "GRANT SELECT ON `TestMain_Probe`.* TO `u`@`%`", "testmain_probe", true)]
    // '\_' stays a literal underscore without case; '%' stays any run.
    [TestCase(0, "GRANT SELECT ON `my\\_app`.* TO `u`@`%`", "My_App", false)]
    [TestCase(1, "GRANT SELECT ON `my\\_app`.* TO `u`@`%`", "My_App", true)]
    [TestCase(2, "GRANT SELECT ON `my\\_app`.* TO `u`@`%`", "My_App", true)]
    [TestCase(0, "GRANT SELECT ON `my\\_app`.* TO `u`@`%`", "MyXApp", false)]
    [TestCase(1, "GRANT SELECT ON `my\\_app`.* TO `u`@`%`", "MyXApp", false)]
    [TestCase(2, "GRANT SELECT ON `my\\_app`.* TO `u`@`%`", "MyXApp", false)]
    [TestCase(0, "GRANT SELECT ON `app%`.* TO `u`@`%`", "AppDb", false)]
    [TestCase(1, "GRANT SELECT ON `app%`.* TO `u`@`%`", "AppDb", true)]
    [TestCase(2, "GRANT SELECT ON `app%`.* TO `u`@`%`", "AppDb", true)]
    [TestCase(1, "GRANT SELECT ON `app%`.* TO `u`@`%`", "OtherDb", false)]
    [TestCase(0, "GRANT SELECT ON `%`.* TO `u`@`%`", "AnyDb", true)]
    [TestCase(1, "GRANT SELECT ON `%`.* TO `u`@`%`", "AnyDb", true)]
    public void ADatabaseGrant_CoversTheNameWithoutCase_OnlyWhereTheServerFoldsNames(int lowerCaseTableNames, string line, string database, bool holds) =>
        Assert.That(MySqlGrants.Holds([line], database, ["SELECT"], lowerCaseTableNames), Is.EqualTo(holds));

    // What is not a right held on a whole database or the server proves nothing.
    [TestCase("GRANT SELECT ON `appdb`.`t0` TO `roley`@`%`")]
    [TestCase("GRANT SELECT (`id`) ON `appdb`.`t0` TO `roley`@`%`")]
    [TestCase("GRANT `r_app`@`%` TO `roley`@`%`")]
    [TestCase("GRANT `r_app` TO `roley`@`%`")]
    [TestCase("GRANT USAGE ON *.* TO `roley`@`%` IDENTIFIED BY PASSWORD '*F21832FA06FBA8A67F5CD5514B23D1C1BC8C2612'")]
    [TestCase("GRANT PROXY ON ''@'' TO 'root'@'localhost' WITH GRANT OPTION")]
    [TestCase("SET DEFAULT ROLE `r_app` FOR `roley`@`%`")]
    [TestCase("GRANT EXECUTE ON PROCEDURE `appdb`.`p` TO `u`@`%`")]
    [TestCase("something this reader has never seen")]
    public void ALineThatIsNotADatabaseOrServerRight_ProvesNothing(string line) =>
        Assert.That(MySqlGrants.Holds([line], "appdb", Routine), Is.False);

    // The cascade guard asks for every database: a right on the server, or on the pattern `%` alone.
    [TestCase("GRANT REFERENCES ON *.* TO `u`@`%`", true)]
    [TestCase("GRANT REFERENCES ON `%`.* TO `u`@`%`", true)]
    [TestCase("GRANT ALL PRIVILEGES ON `appdb`.* TO `u`@`%`", false)]
    [TestCase("GRANT ALL PRIVILEGES ON `app%`.* TO `u`@`%`", false)]
    public void EveryDatabase_IsTheServerOrThePatternPercent(string line, bool holds) =>
        Assert.That(MySqlGrants.Holds([line], null, ["REFERENCES"]), Is.EqualTo(holds));

    // A drift check with its helpers elsewhere proves an account reads a declared table in full from its table grants.
    [TestCase("GRANT SELECT ON `appdb`.`t0` TO `u`@`%`", true)]
    [TestCase("GRANT SELECT, INSERT ON `appdb`.`T0` TO `u`@`%`", true)]
    [TestCase("GRANT ALL PRIVILEGES ON `appdb`.`t0` TO `u`@`%`", true)]
    [TestCase("GRANT SELECT (`id`) ON `appdb`.`t0` TO `u`@`%`", false)]
    [TestCase("GRANT SELECT (`id`), INSERT ON `appdb`.`t0` TO `u`@`%`", false)]
    [TestCase("GRANT SELECT ON `appdb`.`t1` TO `u`@`%`", false)]
    [TestCase("GRANT SELECT ON `other`.`t0` TO `u`@`%`", false)]
    [TestCase("GRANT INSERT ON `appdb`.`t0` TO `u`@`%`", false)]
    [TestCase("GRANT SELECT ON `appdb`.* TO `u`@`%`", false)]
    public void ATableGrant_ProvesSelectOnThatWholeTableOnly(string line, bool holds) =>
        Assert.That(MySqlGrants.HoldsOnTable([line], "appdb", "t0", "SELECT"), Is.EqualTo(holds));
}
