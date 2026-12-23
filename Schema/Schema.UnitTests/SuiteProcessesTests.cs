// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using NUnit.Framework;

namespace Schema.UnitTests;

// scripts/run-suite-processes.sh deals the integration tests to several processes and trusts scripts/suite_processes.py
// to notice a test that ran in none of them. A planner that lost one would turn a short run green.
[TestFixture]
public class SuiteProcessesTests
{
    [Test]
    public void ThePlannersOwnTests_Pass()
    {
        var (exit, output) = CiTestedPathsTests.Python("-B", Path.Join(RepoSources.Root, "scripts", "suite_processes_test.py"));

        Assert.That(exit, Is.EqualTo(0), output);
        Assert.That(output, Does.Match(@"Ran [1-9]\d* tests"), output);
    }
}
