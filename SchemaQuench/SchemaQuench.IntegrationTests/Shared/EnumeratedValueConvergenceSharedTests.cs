// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// Every enumerated value --Validate accepts in any case is declared here in a case other than the one the catalog
/// reports, and deployed twice: the second deploy must change nothing. A value the deploy compares exactly would
/// otherwise rebuild its object on every deploy, and passing --Validate would only hide it.
/// </summary>
public abstract class EnumeratedValueConvergenceSharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "CaseConvergence";

    /// <param name="Name">The property and value, as the failure names it.</param>
    /// <param name="Files">The files to deploy (folder, file name, JSON), declaring the value in a case the catalog does not report.</param>
    /// <param name="Drops">Run after the case, whatever happened, to leave the database as it was.</param>
    /// <param name="SkipReason">Why this server cannot hold the value (its version or edition), or null.</param>
    protected sealed record ConvergenceCase(string Name, (string Folder, string File, string Json)[] Files, string[] Drops, Func<string> SkipReason = null);

    protected abstract IEnumerable<ConvergenceCase> Cases();

    [Test]
    public void AnEnumeratedValueDeclaredInAnotherCase_DeploysOnce_AndTheSecondDeployChangesNothing()
    {
        var failures = new List<string>();
        var walked = new List<string>();
        var skipped = new List<string>();
        foreach (var c in Cases())
        {
            if (c.SkipReason?.Invoke() is { } reason)
            {
                skipped.Add($"{c.Name} ({reason})");
                continue;
            }
            try
            {
                WritePackage("", c.Files.Select(f => f.Folder).Distinct().ToArray());
                foreach (var (folder, file, json) in c.Files) WriteFile(folder, file, json);
                Deploy();
                var second = Deploy();
                if (second.Audit.Count > 0) failures.Add($"{c.Name}: the second deploy changed {second.DescribeAudit()}");
                walked.Add(c.Name);
            }
            // A failed deploy asserts inside the fixture; a refused statement surfaces from the driver. Either names this case.
            catch (AssertionException ex)
            {
                failures.Add($"{c.Name}: {ex.Message}");
            }
            catch (DbException ex)
            {
                failures.Add($"{c.Name}: {ex.Message}");
            }
            finally
            {
                foreach (var drop in c.Drops)
                    try { Exec(drop); } catch (DbException ex) { failures.Add($"{c.Name}: cleanup '{drop}' failed: {ex.Message}"); }
            }
        }

        TestContext.Out.WriteLine($"walked {walked.Count}: {string.Join("; ", walked)}");
        if (skipped.Count > 0) TestContext.Out.WriteLine($"skipped {skipped.Count}: {string.Join("; ", skipped)}");
        Assert.That(failures, Is.Empty, string.Join("\n", failures));
        Assert.That(walked, Is.Not.Empty, "no case ran on this server");
    }
}
