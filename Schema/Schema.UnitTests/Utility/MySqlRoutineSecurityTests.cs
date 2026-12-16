// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

public class MySqlRoutineSecurityTests
{
    [Test]
    public void AnExplicitDefiner_BecomesInvoker()
    {
        var script = "CREATE PROCEDURE `SchemaSmith_A`(IN p INT)\nREADS SQL DATA\nSQL SECURITY DEFINER\nBEGIN\n  SELECT 1;\nEND //";
        Assert.That(MySqlRoutineSecurity.Invoker(script), Does.Contain("SQL SECURITY INVOKER\nBEGIN").And.Not.Contain("DEFINER"));
    }

    [Test]
    public void ARoutineWithNoClause_GetsInvoker_BeforeItsBody()
    {
        var script = "CREATE FUNCTION SchemaSmith_F(p VARCHAR(10))\nRETURNS VARCHAR(10) CHARSET utf8mb4\nDETERMINISTIC\nRETURN p //";
        Assert.That(MySqlRoutineSecurity.Invoker(script), Is.EqualTo(
            "CREATE FUNCTION SchemaSmith_F(p VARCHAR(10))\nRETURNS VARCHAR(10) CHARSET utf8mb4\nDETERMINISTIC\nSQL SECURITY INVOKER\nRETURN p //"));
    }

    [Test]
    public void AnInvokerRoutine_IsLeftAlone_AndParenthesesInParametersDoNotConfuseIt()
    {
        var script = "CREATE PROCEDURE SchemaSmith_B(IN p VARCHAR(128) CHARACTER SET utf8mb4)\nSQL SECURITY INVOKER\nBEGIN\n  SELECT DEFINER FROM t;\nEND //";
        Assert.That(MySqlRoutineSecurity.Invoker(script), Is.EqualTo(script), "the word DEFINER in the body is not the clause");
    }

    // Every kindled MySQL and MariaDB routine, in caller-rights mode, carries SQL SECURITY INVOKER and none DEFINER.
    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void EveryKindledRoutine_RunsWithTheCallersRights_InCallerRightsMode(Platform platform)
    {
        var routines = 0;
        foreach (var s in ForgeKindler.GetKindlingScripts(platform, IngestEncoding.Json))
        {
            var text = ForgeKindler.ResolveKindleScript(s.FileName, platform, s.ReplaceParseJson, s.ReplaceTableDef, callerRights: true);
            foreach (Match m in Regex.Matches(text, @"\bCREATE\s+(?:PROCEDURE|FUNCTION)\s+`?(SchemaSmith_\w+)`?[^\n]*\n(?<header>(?:(?!\n\s*(?:BEGIN|RETURN)\b).)*)", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                routines++;
                Assert.That(m.Groups["header"].Value, Does.Contain("SQL SECURITY INVOKER").And.Not.Contain("SQL SECURITY DEFINER"), $"{s.FileName}: {m.Groups[1].Value}");
            }
        }
        Assert.That(routines, Is.GreaterThan(100), "setup: the routines were found");
        Assert.That(ForgeKindler.ResolveKindleScript("SchemaSmith_RequireOwnDatabase.sql", platform, false, false, callerRights: true), Does.Contain("IF 0 = 1"));
        Assert.That(ForgeKindler.ResolveKindleScript("SchemaSmith_RequireOwnDatabase.sql", platform, false, false), Does.Contain("IF 1 = 1"));
    }

    // A routine with no SQL SECURITY clause runs with its definer's rights, so whose rights a routine runs with is said in
    // every routine rather than left to the default; the routines that change a database say INVOKER.
    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void EveryKindledRoutine_SaysWhoseRightsItRunsWith(Platform platform)
    {
        var missing = new System.Collections.Generic.List<string>();
        var routines = 0;
        foreach (var s in ForgeKindler.GetKindlingScripts(platform, IngestEncoding.Json))
        {
            var text = ForgeKindler.ResolveKindleScript(s.FileName, platform, s.ReplaceParseJson, s.ReplaceTableDef);
            foreach (Match m in Regex.Matches(text, @"\bCREATE\s+(?:PROCEDURE|FUNCTION)\s+`?(SchemaSmith_\w+)`?[^\n]*\n(?<header>(?:(?!\n\s*(?:BEGIN|RETURN)\b).)*)", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                routines++;
                if (!Regex.IsMatch(m.Groups["header"].Value, @"\bSQL\s+SECURITY\s+(DEFINER|INVOKER)\b", RegexOptions.IgnoreCase))
                    missing.Add($"{s.FileName}: {m.Groups[1].Value}");
            }
        }
        Assert.That(routines, Is.GreaterThan(100), "setup: the routines were found");
        Assert.That(missing, Is.Empty, $"{missing.Count} routines with no SQL SECURITY clause, which run with the definer's rights by default: {string.Join("; ", missing)}");
    }

    [Test]
    public void TheStamp_DiffersByMode()
    {
        Assert.That(ForgeKindler.ComputeKindleStamp(Platform.MySQL, callerRights: true), Is.Not.EqualTo(ForgeKindler.ComputeKindleStamp(Platform.MySQL)));
        Assert.That(ForgeKindler.GetKindlingScripts(Platform.MySQL, IngestEncoding.Json).Select(s => s.FileName), Does.Contain("SchemaSmith_RequireOwnDatabase.sql"));
    }
}
