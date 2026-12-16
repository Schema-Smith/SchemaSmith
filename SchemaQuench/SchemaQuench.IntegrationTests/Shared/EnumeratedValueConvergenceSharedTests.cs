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
    /// <param name="Setup">Run before the first deploy: objects the declaration refers to but does not own.</param>
    /// <param name="Holds">A query that counts what the catalog must hold once the value took effect; zero fails the case, so a
    /// value the deploy silently dropped cannot pass as converged.</param>
    protected sealed record ConvergenceCase(string Name, (string Folder, string File, string Json)[] Files, string[] Drops, Func<string> SkipReason = null,
        string[] Setup = null, string Holds = null);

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
                foreach (var sql in c.Setup ?? []) Exec(sql);
                WritePackage("", c.Files.Select(f => f.Folder).Distinct().ToArray());
                foreach (var (folder, file, json) in c.Files) WriteFile(folder, file, json);
                var first = Deploy();
                // The audit is the signal: a first deploy that recorded nothing means it was not read, and then an empty
                // second audit would prove nothing.
                if (first.Audit.Count == 0) failures.Add($"{c.Name}: the first deploy audited nothing");
                var second = Deploy();
                if (second.Audit.Count > 0) failures.Add($"{c.Name}: the second deploy changed {second.DescribeAudit()}");
                if (c.Holds != null && Convert.ToInt64(Scalar(c.Holds)) == 0) failures.Add($"{c.Name}: the catalog does not hold the declared value ({c.Holds})");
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
