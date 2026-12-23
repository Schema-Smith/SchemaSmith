// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// Two test workers share a database, so a test's own call to a converging procedure can be the deadlock victim. A deploy
/// re-runs such a call and a test has to as well, through TransientRetry. The call is followed to where it is executed: the
/// next Execute of a command, or the helper in the same file that takes the SQL.
/// </summary>
[TestFixture]
public class RawProcedureCallTests
{
    private static readonly Regex Call = new(@"\bEXEC(?:UTE)?\s+(?:\[?SchemaSmith\]?\.(?:\[?(?:\w*Quench\w*|RebuildTable)\b|\{)|\{)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // A name followed by the arguments before the literal; a nested call would need the parser this check avoids.
    private static readonly Regex HelperTakesTheLiteral = new(@"\b(\w+)\((?:[\w.]+,\s*)*\$?@?""[^""]*$", RegexOptions.CultureInvariant);
    private static readonly Regex Executed = new(@"\.Execute(?:NonQuery|Scalar|Reader)\(|\b(Exec\w*|Run\w*)\(", RegexOptions.CultureInvariant);
    private static readonly Regex Retried = new(@"TransientRetry\.Run\(|deadlock", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<(string File, string Text)> Tests() =>
        RepoSources.CSharpFiles(includeTestProjects: true)
            .Select(path => (Path: path, File: Path.GetRelativePath(RepoSources.Root, path).Replace('\\', '/')))
            .Where(f => f.File.StartsWith("SchemaQuench/SchemaQuench.IntegrationTests/SqlServer/", StringComparison.Ordinal))
            .Select(f => (f.File, File.ReadAllText(f.Path)));

    private static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    internal static IEnumerable<int> RawCallsIn(string text)
    {
        foreach (var call in Call.Matches(text).Where(m => !text[(text.LastIndexOf('\n', m.Index) + 1)..m.Index].TrimStart().StartsWith("//", StringComparison.Ordinal)))
        {
            var helper = HelperTakesTheLiteral.Match(text[(text.LastIndexOf(';', call.Index) + 1)..call.Index]);
            if (helper.Success)
            {
                if (!HelperRetries(text, helper.Groups[1].Value)) yield return LineOf(text, call.Index);
                continue;
            }

            var run = Executed.Match(text, call.Index);
            if (!run.Success) continue;
            var retried = run.Groups[1].Success
                          && (text[..run.Index].EndsWith("TransientRetry.", StringComparison.Ordinal) || HelperRetries(text, run.Groups[1].Value));
            if (!retried) yield return LineOf(text, call.Index);
        }
    }

    // A helper that is not in the file is a base class's, and those retry.
    private static bool HelperRetries(string text, string name)
    {
        var definition = Regex.Match(text, $@"^[ \t]*(?:(?:public|private|protected|internal|static|override)\s+)*[\w<>\[\]?]+\s+{Regex.Escape(name)}\([^\n]*\)\s*(?:=>[^;]*;|\{{)", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        if (!definition.Success) return true;
        var body = text[definition.Index..];
        if (definition.Value.EndsWith('{'))
        {
            var indent = Regex.Match(definition.Value, @"^[ \t]*").Value;
            var end = Regex.Match(body, $@"^{indent}\}}", RegexOptions.Multiline);
            if (end.Success) body = body[..end.Index];
        }
        else body = definition.Value;
        return Retried.IsMatch(body);
    }

    [Test]
    public void ATestsOwnCallToAConvergingProcedure_IsRetriedOnContention()
    {
        var tests = Tests().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(tests.Sum(t => Call.Matches(t.Text).Count), Is.GreaterThan(80), "the search finds the calls; fewer means it is looking in the wrong place");
            Assert.That(string.Join("\n", tests.SelectMany(t => RawCallsIn(t.Text).Select(line => $"{t.File}:{line}"))), Is.Empty,
                "run it through TransientRetry.Run, as a deploy re-runs it");
        });
    }

    private const string Raw = "cmd.CommandText = $\"EXEC SchemaSmith.TableQuench '{x}'\";\ncmd.ExecuteNonQuery();\n";
    private const string Wrapped = "cmd.CommandText = $\"EXEC SchemaSmith.TableQuench '{x}'\";\nTransientRetry.Run(() => cmd.ExecuteNonQuery());\n";
    private const string RawHelper = "    private static void Exec(IDbCommand cmd, string sql)\n    {\n        cmd.CommandText = sql;\n        cmd.ExecuteNonQuery();\n    }\n    // TransientRetry.Run( in another member\n";
    private const string RetryingHelper = "    private static void Exec(IDbCommand cmd, string sql)\n    {\n        cmd.CommandText = sql;\n        TransientRetry.Run(() => cmd.ExecuteNonQuery());\n    }\n";

    [TestCase(Raw, 1)]
    [TestCase(Wrapped, 0)]
    [TestCase("cmd.CommandText = $\"EXEC {proc} '{x}'\";\ncmd.ExecuteNonQuery();\n", 1)]
    [TestCase("Exec(cmd, \"EXEC [SchemaSmith].[IndexOnlyQuench] 1\");\n" + RawHelper, 1)]
    [TestCase("Exec(cmd, \"EXEC [SchemaSmith].[IndexOnlyQuench] 1\");\n" + RetryingHelper, 0)]
    [TestCase("var sql = \"EXEC SchemaSmith.RebuildTable 1\";\nExec(cmd, sql);\n" + RawHelper, 1)]
    [TestCase("Exec(\"EXEC SchemaSmith.TableQuench 1\");\n", 0)]
    [TestCase("// EXEC SchemaSmith.TableQuench by hand\ncmd.ExecuteNonQuery();\n", 0)]
    [TestCase("cmd.CommandText = \"EXEC SchemaSmith.PrintDowngrade 1\";\ncmd.ExecuteNonQuery();\n", 0)]
    public void TheSearch_FollowsACallToItsExecution(string text, int raw) =>
        Assert.That(RawCallsIn(text).Count(), Is.EqualTo(raw));
}
