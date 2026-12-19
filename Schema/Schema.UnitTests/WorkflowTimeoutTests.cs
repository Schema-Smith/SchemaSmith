// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

// A job with no timeout-minutes runs to GitHub's six-hour limit when a test or a step hangs, on every leg at once.
[TestFixture]
public class WorkflowTimeoutTests
{
    private static readonly Regex JobKey = new(@"^  ([A-Za-z0-9_-]+):\s*$", RegexOptions.Compiled);

    internal static List<string> JobsWithoutTimeout(string[] workflowLines)
    {
        var missing = new List<string>();
        var inJobs = false;
        string job = null;
        var hasTimeout = false;
        foreach (var line in workflowLines)
        {
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                if (job != null && !hasTimeout) missing.Add(job);
                job = null;
                inJobs = line.TrimEnd() == "jobs:";
                continue;
            }
            if (!inJobs) continue;
            var key = JobKey.Match(line);
            if (key.Success)
            {
                if (job != null && !hasTimeout) missing.Add(job);
                job = key.Groups[1].Value;
                hasTimeout = false;
            }
            else if (job != null && Regex.IsMatch(line, @"^    timeout-minutes:\s*\d+")) hasTimeout = true;
        }
        if (job != null && !hasTimeout) missing.Add(job);
        return missing;
    }

    [Test]
    public void EveryWorkflowJob_HasATimeout()
    {
        var missing = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Join(RepoSources.Root, ".github", "workflows"), "*.yml"))
            foreach (var job in JobsWithoutTimeout(File.ReadAllLines(file)))
                missing.Add($"{Path.GetFileName(file)}: {job}");
        Assert.That(missing, Is.Empty,
            "jobs with no timeout-minutes run to the six-hour limit when they hang: " + string.Join(", ", missing));
    }

    // One hung test otherwise holds its leg to the job's limit and the log never says which test it was.
    [Test]
    public void EveryIntegrationTestStepInCi_NamesAHungTest()
    {
        var lines = File.ReadAllLines(Path.Join(RepoSources.Root, ".github", "workflows", "continuous-integration.yml"));
        var steps = new List<string>();
        var missing = new List<string>();
        foreach (var line in lines)
        {
            if (!line.Contains("IntegrationTests.csproj --no-build") && !line.Contains("run-sqlserver-shards.sh TestResults")) continue;
            steps.Add(line);
            if (!line.Contains("--blame-hang-timeout")) missing.Add(line.Trim());
        }
        Assert.That(steps, Has.Count.GreaterThanOrEqualTo(14), "the integration steps were not found; the match is stale");
        Assert.That(missing, Is.Empty, "integration steps without --blame-hang-timeout: " + string.Join(" | ", missing));
    }

    [Test]
    public void TheReader_FindsAJobWithoutATimeout_AndNotOneWithIt()
    {
        string[] workflow =
        [
            "on: push", "jobs:", "  timed:", "    runs-on: ubuntu-latest", "    timeout-minutes: 10", "    steps:",
            "      - run: echo", "  untimed:", "    runs-on: ubuntu-latest", "    steps:", "      - timeout-minutes: 5",
        ];
        Assert.That(JobsWithoutTimeout(workflow), Is.EqualTo(new[] { "untimed" }),
            "a step's timeout is not the job's");
    }
}
